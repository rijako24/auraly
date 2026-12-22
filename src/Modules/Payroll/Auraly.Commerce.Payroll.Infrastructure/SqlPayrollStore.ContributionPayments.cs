using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Auraly.Commerce.Payroll.Application;
using Auraly.Commerce.Payroll.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Payroll.Infrastructure;

public sealed partial class SqlPayrollStore
{
    private const int ContributionHistoryPageSize = 20;
    private const string ContributionPaymentProjection = """
        SELECT batch.PaymentBatchId,batch.PaymentDate,batch.ReferenceNumber,batch.PaymentMethodName,
               batch.TotalAmount,posting.AccountingStatus,posting.IsPaid
        FROM payroll.PaymentBatches batch JOIN payroll.PaymentBatchPostingStatus posting
          ON posting.PaymentBatchId=batch.PaymentBatchId AND posting.TenantId=batch.TenantId AND posting.BusinessId=batch.BusinessId
        WHERE batch.TenantId=@TenantId AND batch.BusinessId=@BusinessId AND batch.ContributionPeriod=@Period
        """;

    public async Task<PayrollContributionWorkspace> GetContributionWorkspaceAsync(PayrollUserIdentity user,
        DateOnly period,int page,CancellationToken ct)
    {
        await using var connection=connections.Create();
        await connection.OpenAsync(ct);
        return await ReadContributionWorkspaceAsync(connection,null,user,period,page,ct);
    }

    public async Task<PayrollContributionPaymentAcceptance> PayContributionsAsync(PayrollUserIdentity user,
        PayPayrollContributionsRequest request,CancellationToken ct)
    {
        await using var connection=connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        try
        {
            var input = await ReadContributionPaymentInputAsync(connection,transaction,user,request,ct);
            var result = input.Payment;
            if (result is null)
            {
                if (input.Liabilities.Count==0 || input.Form is null ||
                    input.Liabilities.Sum(line=>line.Amount)!=request.ExpectedTotal)
                    throw new PayrollConflictException("El saldo de aportes cambió. Actualiza el período y revisa el valor de la planilla.");
                result = await AcceptContributionPaymentAsync(connection,transaction,user,request,input.Form,input.Liabilities,ct);
            }
            var workspace=await ReadContributionWorkspaceAsync(connection,transaction,user,request.Period,1,ct);
            await transaction.CommitAsync(ct);
            return new(result,workspace,input.SignalPublished);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627 or 51735)
        {
            throw new PayrollConflictException(ex.Number==51735?ex.Message:"Ya existe un egreso con esa referencia o identificador.");
        }
    }

    private static async Task<ContributionPaymentInput> ReadContributionPaymentInputAsync(SqlConnection connection,
        SqlTransaction transaction,PayrollUserIdentity user,PayPayrollContributionsRequest request,CancellationToken ct)
    {
        await using var command=new SqlCommand($"""
            DECLARE @Lock int;
            EXEC @Lock=sys.sp_getapplock @Resource=@Resource,@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=5000;
            IF @Lock<0 THROW 51735,N'Hay otro egreso en curso para este período. Actualiza el saldo.',1;

            {ContributionPaymentProjection} AND batch.PaymentBatchId=@BatchId;
            SELECT source.PayloadJson,batch.PaymentMethodId,
              CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM payroll.OutboxMessages signal
                WHERE signal.AggregateId=batch.PaymentBatchId AND signal.TenantId=batch.TenantId
                  AND signal.BusinessId=batch.BusinessId AND signal.MessageType=N'AccountingPostingRequested'
                  AND signal.PublishedAt IS NOT NULL) THEN 1 ELSE 0 END)
            FROM payroll.PaymentBatches batch
            JOIN dbo.AccountingSourceDocuments source ON source.TenantId=batch.TenantId AND source.BusinessId=batch.BusinessId
              AND source.SourceDocumentId=batch.PaymentBatchId AND source.SourceDocumentType=N'PayrollContributionPayment'
            WHERE batch.TenantId=@TenantId AND batch.BusinessId=@BusinessId AND batch.ContributionPeriod=@Period
              AND batch.PaymentBatchId=@BatchId;
            IF EXISTS(SELECT 1 FROM payroll.PaymentBatches WHERE PaymentBatchId=@BatchId)
                RETURN;

            IF EXISTS(SELECT 1 FROM payroll.PaymentBatches WHERE TenantId=@TenantId AND BusinessId=@BusinessId
                AND ContributionPeriod=@Period AND ReferenceNumber=@Reference)
                THROW 51735,N'Ya existe un egreso con esa referencia de planilla en el período.',1;
            IF NOT EXISTS(SELECT 1 FROM dbo.AccountingTenantSettings WITH(HOLDLOCK)
                WHERE TenantId=@TenantId AND Status=N'Ready' AND EffectiveFrom<=@PaymentDate)
                OR EXISTS(SELECT 1 FROM dbo.AccountingPeriods WITH(HOLDLOCK)
                    WHERE TenantId=@TenantId AND Status=N'Closed' AND @PaymentDate BETWEEN StartsOn AND EndsOn)
                THROW 51735,N'La fecha del egreso debe pertenecer a un período contable habilitado.',1;

            SELECT runMethod.OptionId, form.MethodCode,form.Code,form.Name,form.Version,business.TimeZone
            FROM reference.PaymentMethodDetails form
            JOIN payroll.CatalogOptions runMethod ON runMethod.CatalogCode=N'payroll-payment-method'
                AND runMethod.Code=form.MethodCode AND runMethod.IsActive=1
            JOIN dbo.Businesses business ON business.BusinessId=@BusinessId AND business.TenantId=form.TenantId
            WHERE form.TenantId=@TenantId AND form.PaymentMethodId=@FormId AND form.UseForPayroll=1
                AND form.IsActive=1 AND form.IsReady=1 AND form.MethodCode IN(N'Cash',N'Transfer');

            SELECT TOP(2001) balance.PartyId,balance.AccountId,balance.CostCenterId,balance.Available,
                   CONVERT(bit,CASE WHEN account.IsActive=1 AND account.AllowsPosting=1 AND balance.CostCenterId IS NOT NULL
                     THEN 1 ELSE 0 END) AccountReady
            FROM payroll.ContributionBalances(@TenantId,@BusinessId,@Period) balance
            JOIN OPENJSON(@Parties) WITH(PartyId uniqueidentifier '$') selected ON selected.PartyId=balance.PartyId
            LEFT JOIN dbo.AccountingAccounts account ON account.TenantId=@TenantId AND account.AccountId=balance.AccountId
            WHERE balance.Available<>0 ORDER BY balance.PartyId,balance.AccountId,balance.CostCenterId;
            """,connection,transaction);
        AddContributionScope(command,user,request.Period);
        command.Parameters.AddWithValue("@BatchId",request.PaymentBatchId);
        command.Parameters.AddWithValue("@Resource",$"payroll-contributions:{user.TenantId:D}:{user.BusinessId:D}:{request.Period:yyyyMM}");
        command.Parameters.Add("@Reference",SqlDbType.NVarChar,100).Value=request.Reference;
        command.Parameters.Add("@PaymentDate",SqlDbType.Date).Value=request.PaymentDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.AddWithValue("@FormId",request.PaymentMethodId);
        command.Parameters.Add("@Parties",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(request.PartyIds,Json);
        await using var reader=await command.ExecuteReaderAsync(ct);
        var existing=await reader.ReadAsync(ct)?ReadContributionPayment(reader):null;
        await reader.NextResultAsync(ct);
        if (existing is not null)
        {
            if (!await reader.ReadAsync(ct)) throw new PayrollConflictException("Falta el soporte contable del egreso registrado.");
            var source=JsonSerializer.Deserialize<PayrollContributionPaymentSource>(reader.GetString(0),Json)
                ?? throw new InvalidOperationException("Missing payroll contribution payment source.");
            if (existing.Reference!=request.Reference || existing.PaymentDate!=request.PaymentDate ||
                existing.Total!=request.ExpectedTotal || reader.GetGuid(1)!=request.PaymentMethodId ||
                !source.Liabilities.Select(line=>line.PartyId).ToHashSet().SetEquals(request.PartyIds))
                throw new PayrollConflictException("El identificador del egreso ya se usó con otros datos.");
            return new(existing,reader.GetBoolean(2),null,[]);
        }

        if (!await reader.NextResultAsync(ct))
            throw new PayrollConflictException("El identificador del egreso ya está en uso.");
        if (!await reader.ReadAsync(ct))
            throw new PayrollConflictException("Selecciona una forma de pago activa y habilitada para nómina.");
        var form=new ContributionPaymentForm(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),
            reader.GetString(3),reader.GetInt32(4),reader.GetString(5));
        await reader.NextResultAsync(ct);
        var liabilities=new List<PayrollContributionLiability>();
        while (await reader.ReadAsync(ct))
        {
            if (liabilities.Count>=2000 || !reader.GetBoolean(4) || reader.GetDecimal(3)<=0)
                throw new PayrollConflictException("Revisa los ajustes y las cuentas originales del saldo antes de registrar el egreso.");
            liabilities.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),reader.GetDecimal(3)));
        }
        if (liabilities.Select(line=>line.PartyId).Distinct().Count()!=request.PartyIds.Count)
            throw new PayrollConflictException("Una entidad seleccionada ya no tiene aportes disponibles.");
        return new(null,false,form,liabilities);
    }

    private async Task<PayrollContributionPaymentView> AcceptContributionPaymentAsync(SqlConnection connection,
        SqlTransaction transaction,PayrollUserIdentity user,PayPayrollContributionsRequest request,
        ContributionPaymentForm form,IReadOnlyList<PayrollContributionLiability> liabilities,CancellationToken ct)
    {
        var payload=JsonSerializer.Serialize(new PayrollContributionPaymentSource(request.PaymentBatchId,request.Period,
            request.PaymentMethodId,form.MethodCode,request.Reference,liabilities),Json);
        var now=timeProvider.GetUtcNow();
        var local=request.PaymentDate.ToDateTime(new TimeOnly(12,0));
        var occurredAt=new DateTimeOffset(local,TimeZoneInfo.FindSystemTimeZoneById(form.TimeZone).GetUtcOffset(local));
        await using var command=new SqlCommand($"""
            INSERT payroll.PaymentBatches(PaymentBatchId,TenantId,BusinessId,PaymentDate,
                ContributionPeriod,PaymentMethodOptionId,PaymentMethodId,PaymentMethodTypeCode,
                PaymentMethodCode,PaymentMethodName,PaymentMethodVersion,ReferenceNumber,Status,
                TotalAmount,CreatedBy,CreatedAt,ConfirmedBy,ConfirmedAt)
            VALUES(@BatchId,@TenantId,@BusinessId,@PaymentDate,
                @Period,@Option,@FormId,@MethodCode,@FormCode,@FormName,@FormVersion,@Reference,N'Confirmed',
                @Total,@UserId,@Now,@UserId,@Now);

            DECLARE @Sources nvarchar(max)=(SELECT @BatchId DocumentId,N'PayrollContributionPayment' DocumentType,
                @BusinessId BusinessId,@Payload Payload,CONVERT(varchar(64),@Hash,2) Hash,
                @OccurredAt OccurredAt,@JobId JobId FOR JSON PATH);
            EXEC dbo.AccountingSourcesAccept @TenantId,@Sources,@Now,1;
            INSERT payroll.OutboxMessages(OutboxMessageId,TenantId,BusinessId,AggregateId,MessageType,PayloadJson,OccurredAt,AttemptCount)
            VALUES(@OutboxId,@TenantId,@BusinessId,@BatchId,N'AccountingPostingRequested',@Notification,@Now,0);
            {ContributionPaymentProjection} AND batch.PaymentBatchId=@BatchId;
            """,connection,transaction);
        AddContributionScope(command,user,request.Period);
        command.Parameters.AddWithValue("@BatchId",request.PaymentBatchId);
        command.Parameters.Add("@PaymentDate",SqlDbType.Date).Value=request.PaymentDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.AddWithValue("@Option",form.OptionId);
        command.Parameters.AddWithValue("@FormId",request.PaymentMethodId);
        command.Parameters.Add("@MethodCode",SqlDbType.NVarChar,32).Value=form.MethodCode;
        command.Parameters.Add("@FormCode",SqlDbType.NVarChar,64).Value=form.Code;
        command.Parameters.Add("@FormName",SqlDbType.NVarChar,160).Value=form.Name;
        command.Parameters.AddWithValue("@FormVersion",form.Version);
        command.Parameters.Add("@Reference",SqlDbType.NVarChar,100).Value=request.Reference;
        command.Parameters.Add(new SqlParameter("@Total",SqlDbType.Decimal){Precision=19,Scale=4,Value=request.ExpectedTotal});
        command.Parameters.AddWithValue("@UserId",user.UserId);
        command.Parameters.AddWithValue("@Now",now);
        command.Parameters.Add("@Payload",SqlDbType.NVarChar,-1).Value=payload;
        command.Parameters.Add("@Hash",SqlDbType.Binary,32).Value=SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        command.Parameters.AddWithValue("@OccurredAt",occurredAt);
        command.Parameters.AddWithValue("@JobId",ids.NewId());
        command.Parameters.AddWithValue("@OutboxId",ids.NewId());
        command.Parameters.Add("@Notification",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(new {
            DocumentId=request.PaymentBatchId,DocumentType=PayrollAccountingDocumentTypes.ContributionPayment,BusinessId=user.BusinessId},Json);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Missing accepted payroll contribution payment.");
        return ReadContributionPayment(reader);
    }

    private static async Task<PayrollContributionWorkspace> ReadContributionWorkspaceAsync(SqlConnection connection,
        SqlTransaction? transaction,PayrollUserIdentity user,DateOnly period,int page,CancellationToken ct)
    {
        await using var command=new SqlCommand($"""
            SELECT TOP(251) party.PartyId,COALESCE(party.DisplayName,party.LegalName),party.Identification,
               SUM(balance.Accrued),SUM(balance.InProcess),SUM(balance.Paid),SUM(balance.Available),
               CONVERT(bit,CASE WHEN SUM(balance.Available)>0 AND MIN(balance.Available)>=0 AND
                  MAX(CASE WHEN balance.Available<>0 AND
                    (account.IsActive<>1 OR account.AllowsPosting<>1 OR account.AccountId IS NULL OR balance.CostCenterId IS NULL)
                    THEN 1 ELSE 0 END)=0 THEN 1 ELSE 0 END)
            FROM payroll.ContributionBalances(@TenantId,@BusinessId,@Period) balance
            JOIN dbo.Parties party ON party.TenantId=@TenantId AND party.PartyId=balance.PartyId
            LEFT JOIN dbo.AccountingAccounts account ON account.TenantId=@TenantId AND account.AccountId=balance.AccountId
            GROUP BY party.PartyId,party.DisplayName,party.LegalName,party.Identification
            ORDER BY COALESCE(party.DisplayName,party.LegalName),party.PartyId;
            SELECT COUNT(*) FROM payroll.PaymentBatches
            WHERE TenantId=@TenantId AND BusinessId=@BusinessId AND ContributionPeriod=@Period;
            {ContributionPaymentProjection}
            ORDER BY batch.PaymentDate DESC,batch.CreatedAt DESC,batch.PaymentBatchId
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """,connection,transaction);
        AddContributionScope(command,user,period);
        command.Parameters.AddWithValue("@Offset",(page-1L)*ContributionHistoryPageSize);
        command.Parameters.AddWithValue("@PageSize",ContributionHistoryPageSize);
        await using var reader=await command.ExecuteReaderAsync(ct);
        var balances=new List<PayrollContributionBalance>();
        while (await reader.ReadAsync(ct))
        {
            if (balances.Count==PayrollPaymentLimits.MaximumContributionEntities)
                throw new PayrollConflictException("El período supera el límite de entidades admitido para el egreso.");
            balances.Add(new(reader.GetGuid(0),reader.GetString(1),NullableString(reader,2),
                reader.GetDecimal(3),reader.GetDecimal(4),reader.GetDecimal(5),reader.GetDecimal(6),reader.GetBoolean(7)));
        }
        await reader.NextResultAsync(ct);
        await reader.ReadAsync(ct);
        var count=reader.GetInt32(0);
        await reader.NextResultAsync(ct);
        var payments=new List<PayrollContributionPaymentView>();
        while (await reader.ReadAsync(ct)) payments.Add(ReadContributionPayment(reader));
        return new(period,balances,new(payments,page,ContributionHistoryPageSize,count,
            (int)Math.Ceiling((decimal)count/ContributionHistoryPageSize)));
    }

    private static PayrollContributionPaymentView ReadContributionPayment(SqlDataReader reader) =>
        new(reader.GetGuid(0),DateOnly.FromDateTime(reader.GetDateTime(1)),reader.GetString(2),reader.GetString(3),
            reader.GetDecimal(4),NullableString(reader,5),reader.GetBoolean(6));

    private static void AddContributionScope(SqlCommand command,PayrollUserIdentity user,DateOnly period)
    {
        command.Parameters.AddWithValue("@TenantId",user.TenantId);
        command.Parameters.AddWithValue("@BusinessId",user.BusinessId);
        command.Parameters.Add("@Period",SqlDbType.Date).Value=period.ToDateTime(TimeOnly.MinValue);
    }

    private sealed record ContributionPaymentForm(Guid OptionId,string MethodCode,string Code,string Name,int Version,string TimeZone);
    private sealed record ContributionPaymentInput(PayrollContributionPaymentView? Payment,bool SignalPublished,
        ContributionPaymentForm? Form,IReadOnlyList<PayrollContributionLiability> Liabilities);
}
