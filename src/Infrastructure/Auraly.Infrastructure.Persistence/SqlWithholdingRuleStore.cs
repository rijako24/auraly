using System.Data;
using System.Text.Json;
using Auraly.BuildingBlocks.Infrastructure;
using Auraly.Commerce.Taxation.Application;
using Auraly.Commerce.Taxation.Domain;
using Auraly.Commerce.Taxation.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlWithholdingRuleStore(
    SqlServerConnectionFactory connections, TimeProvider timeProvider) : IWithholdingRuleStore
{
    public async Task<AppliedWithholdingReportView> ListAppliedAsync(
        Guid tenantId, Guid businessId, DateOnly from, DateOnly to,
        int page, int pageSize, CancellationToken ct, bool sales)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            -- The tax snapshot owns the scoped facts. Resolve source metadata,
            -- including the potentially large fiscal JSON, only for this page.
            SELECT s.DocumentId,s.DocumentId LineDocumentId,s.DocumentType,s.RecognizedAt,
              CASE WHEN s.DocumentType IN(N'PurchaseReturn',N'SalesReturn') THEN -1 ELSE 1 END Direction
            INTO #AppliedDocuments
            FROM dbo.DocumentWithholdingSnapshots s
            JOIN dbo.Businesses b ON b.BusinessId=s.BusinessId AND b.TenantId=@TenantId
            LEFT JOIN dbo.Expenses e ON s.DocumentType=N'Expense'
              AND e.ExpenseId=s.DocumentId AND e.BusinessId=s.BusinessId
            -- The immutable voucher type already distinguishes a collection from a payment.
            -- Classify once per document without scanning its retention lines or tax catalog.
            LEFT JOIN dbo.AccountingSourceDocuments source ON s.DocumentType=N'ManualAccountingVoucher'
              AND source.SourceDocumentType=N'ManualAccountingVoucher' AND source.SourceDocumentId=s.DocumentId
              AND source.BusinessId=@BusinessId AND source.TenantId=@TenantId
            WHERE s.BusinessId=@BusinessId AND s.WithholdingTotal>0 AND s.RecognizedAt>=@From AND s.RecognizedAt<@ToExclusive
              AND ((@Sales=0 AND s.DocumentType IN (N'Expense',N'GoodsReceipt',N'GoodsReceiptCostDocument',N'PurchaseReturn'))
                OR (@Sales=1 AND s.DocumentType IN (N'SalesReceipt',N'SalesInvoice',N'SalesReturn'))
                OR (s.DocumentType=N'ManualAccountingVoucher'
                    AND @Sales=CASE WHEN source.VoucherTypeCode=N'CashReceipt' THEN 1 ELSE 0 END))
              AND (s.DocumentType<>N'ManualAccountingVoucher'
                OR source.VoucherTypeCode=N'SupportDocument'
                OR (source.SourceDocumentId IS NULL AND EXISTS(
                    SELECT 1 FROM dbo.FiscalDocuments fiscal
                    WHERE fiscal.DocumentId=s.DocumentId AND fiscal.SourceDocumentType=s.DocumentType
                      AND fiscal.BusinessId=@BusinessId AND fiscal.FiscalDocumentType=N'SupportDocument'))
                OR (EXISTS(SELECT 1 FROM dbo.AccountingEntries posted
                    WHERE posted.SourceDocumentId=s.DocumentId AND posted.SourceDocumentType=s.DocumentType
                      AND posted.TenantId=@TenantId AND posted.BusinessId=@BusinessId)
                AND NOT EXISTS(SELECT 1 FROM dbo.AccountingSourceDocuments reversal
                  JOIN dbo.AccountingEntries posted ON posted.SourceDocumentId=reversal.SourceDocumentId
                    AND posted.SourceDocumentType=reversal.SourceDocumentType AND posted.BusinessId=reversal.BusinessId
                  WHERE reversal.TenantId=@TenantId AND reversal.BusinessId=@BusinessId
                    AND reversal.ReversesDocumentId=s.DocumentId AND reversal.OccurredAt<@ToExclusive)))
              AND (e.ExpenseId IS NULL OR e.CancelledAt IS NULL OR e.CancelledAt>=@ToExclusive)
              AND (s.DocumentType NOT IN(N'PurchaseReturn',N'SalesReturn') OR EXISTS(
                SELECT 1 FROM dbo.AccountingPostingJobs completed
                WHERE completed.SourceDocumentId=s.DocumentId AND completed.SourceDocumentType=s.DocumentType
                  AND completed.BusinessId=@BusinessId AND completed.Status IN(N'Posted',N'CommercialEffectsApplied')))
              AND NOT EXISTS(SELECT 1 FROM dbo.Payables payable
                JOIN accounting.SourcePositionIndex target ON target.BusinessId=payable.BusinessId
                  AND target.SubledgerKind=N'Payable' AND target.SubledgerId=payable.PayableId AND target.EffectKind=N'Cancellation'
                JOIN dbo.PayableTransactions applied ON applied.PayableTransactionId=target.EffectId
                  AND applied.PayableId=payable.PayableId AND applied.TransactionType=N'Credit'
                  AND applied.SourceDocumentId=target.SourceDocumentId AND applied.SourceDocumentType=target.SourceDocumentType
                WHERE s.DocumentType=N'ManualAccountingVoucher' AND payable.SourceDocumentId=s.DocumentId
                  AND payable.SourceDocumentType=s.DocumentType AND payable.BusinessId=@BusinessId
                  AND applied.OccurredAt<@ToExclusive);

            -- The correction reverses the original note on the correction date.
            -- Preserve the original signed rows in their own reporting period.
            IF @Sales=0
              INSERT #AppliedDocuments(DocumentId,LineDocumentId,DocumentType,RecognizedAt,Direction)
              SELECT r.PurchaseReturnId,r.ReplacesReturnId,N'PurchaseReturn',r.ReturnedAt,1
              FROM dbo.PurchaseReturns r
              JOIN dbo.DocumentWithholdingSnapshots prior ON prior.DocumentId=r.ReplacesReturnId
                AND prior.DocumentType=N'PurchaseReturn' AND prior.BusinessId=r.BusinessId AND prior.WithholdingTotal>0
              JOIN dbo.AccountingPostingJobs job ON job.SourceDocumentId=r.PurchaseReturnId AND job.SourceDocumentType=N'PurchaseReturn'
                AND job.BusinessId=r.BusinessId AND job.TenantId=@TenantId AND job.Status=N'Posted'
              WHERE r.BusinessId=@BusinessId AND r.ReturnedAt>=@From AND r.ReturnedAt<@ToExclusive;

            SELECT COUNT_BIG(*),
                   COALESCE(SUM(CASE WHEN l.Kind=N'IncomeTax' THEN l.Amount*d.Direction ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN l.Kind=N'Vat' THEN l.Amount*d.Direction ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN l.Kind=N'IndustryCommerce' THEN l.Amount*d.Direction ELSE 0 END),0)
            FROM #AppliedDocuments d JOIN dbo.DocumentWithholdingLines l
              ON l.DocumentId=d.LineDocumentId AND l.DocumentType=d.DocumentType;

            WITH page AS (
                SELECT d.DocumentId,d.DocumentType,CASE WHEN d.LineDocumentId<>d.DocumentId THEN -l.LineNumber ELSE l.LineNumber END LineNumber,d.RecognizedAt,
                       l.ManualLineId,l.Kind,l.Name,l.RuleCode,l.JurisdictionCode,l.TaxableBase*d.Direction TaxableBase,l.Rate,l.Amount*d.Direction Amount,
                       CONVERT(bit,CASE WHEN l.ManualLineId IS NULL THEN 0 ELSE 1 END) AS IsManual
                FROM #AppliedDocuments d JOIN dbo.DocumentWithholdingLines l
                  ON l.DocumentId=d.LineDocumentId AND l.DocumentType=d.DocumentType
                ORDER BY d.RecognizedAt DESC,d.DocumentId DESC,d.Direction,l.LineNumber DESC
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY
            )
            SELECT page.DocumentId,page.DocumentType,page.LineNumber,page.RecognizedAt,
                   COALESCE(purchaseReturn.DocumentNumber,salesReturn.DocumentNumber,e.DocumentNumber,g.DocumentNumber,c.DocumentNumber,manual.FiscalNumber,
                       sale.FiscalNumber,sale.DocumentNumber,entry.EntryNumber),
                   COALESCE(supplier.Name,sale.CustomerNameSnapshot,journalLine.PartyNameSnapshot,payee.Name),
                   COALESCE(supplier.Identification,sale.CustomerIdentification,journalLine.PartyIdentificationSnapshot,payee.Identification),
                   page.Kind,page.Name,page.RuleCode,page.JurisdictionCode,
                   page.TaxableBase,page.Rate,page.Amount,page.IsManual,
                   COALESCE(documentType.Label,page.DocumentType),COALESCE(kind.Label,page.Kind)
            FROM page
            LEFT JOIN dbo.Expenses e ON page.DocumentType=N'Expense'
              AND e.ExpenseId=page.DocumentId AND e.BusinessId=@BusinessId
            LEFT JOIN dbo.GoodsReceipts g ON page.DocumentType=N'GoodsReceipt'
              AND g.GoodsReceiptId=page.DocumentId AND g.BusinessId=@BusinessId
            LEFT JOIN purchasing.GoodsReceiptCostDocuments c
              ON page.DocumentType=N'GoodsReceiptCostDocument' AND c.CostDocumentId=page.DocumentId
              AND c.SourceEntryId IS NULL
              AND EXISTS(SELECT 1 FROM dbo.GoodsReceipts parent
                WHERE parent.GoodsReceiptId=c.GoodsReceiptId AND parent.BusinessId=@BusinessId)
            LEFT JOIN dbo.PurchaseReturns purchaseReturn ON page.DocumentType=N'PurchaseReturn'
              AND purchaseReturn.PurchaseReturnId=page.DocumentId AND purchaseReturn.BusinessId=@BusinessId
            LEFT JOIN dbo.SalesReturns salesReturn ON page.DocumentType=N'SalesReturn'
              AND salesReturn.ReturnId=page.DocumentId AND salesReturn.BusinessId=@BusinessId
            LEFT JOIN dbo.SalesDocuments sale ON sale.DocumentId=COALESCE(salesReturn.OriginalDocumentId,page.DocumentId)
              AND (salesReturn.ReturnId IS NOT NULL OR sale.DocumentType=page.DocumentType) AND sale.BusinessId=@BusinessId
            LEFT JOIN dbo.AccountingEntries entry ON page.DocumentType=N'ManualAccountingVoucher'
              AND entry.SourceDocumentId=page.DocumentId AND entry.SourceDocumentType=page.DocumentType
              AND entry.TenantId=@TenantId AND entry.BusinessId=@BusinessId
            LEFT JOIN dbo.AccountingEntryLines journalLine ON journalLine.EntryId=entry.EntryId
              AND journalLine.SourceLineId=page.ManualLineId
            LEFT JOIN dbo.Suppliers payee ON payee.PartyId=journalLine.PartyId AND payee.TenantId=@TenantId
              AND @Sales=0
            LEFT JOIN dbo.FiscalDocuments manual ON page.DocumentType=N'ManualAccountingVoucher'
              AND manual.DocumentId=page.DocumentId AND manual.BusinessId=@BusinessId
              AND manual.SourceDocumentType=page.DocumentType AND manual.FiscalDocumentType=N'SupportDocument'
            LEFT JOIN fiscal.PurchaseSupportFiscalSnapshots manualSnapshot ON manualSnapshot.DocumentId=manual.DocumentId
            LEFT JOIN dbo.Suppliers supplier ON supplier.SupplierId=COALESCE(purchaseReturn.SupplierId,e.SupplierId,g.SupplierId,c.SupplierId,
                TRY_CONVERT(uniqueidentifier,JSON_VALUE(manualSnapshot.SnapshotJson,'$.manualAcquisition.supplierId')))
              AND supplier.TenantId=@TenantId
            LEFT JOIN reference.Options documentType ON documentType.CatalogCode=N'accounting-document-type'
              AND documentType.Code=page.DocumentType
            LEFT JOIN reference.Options kind ON kind.CatalogCode=N'accounting-withholding-kind' AND kind.Code=page.Kind
            ORDER BY page.RecognizedAt DESC,page.DocumentId DESC,page.LineNumber DESC;
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@BusinessId", SqlDbType.UniqueIdentifier).Value = businessId;
        command.Parameters.AddWithValue("@Sales", sales);
        command.Parameters.Add("@From", SqlDbType.DateTimeOffset).Value =
            new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(-5));
        command.Parameters.Add("@ToExclusive", SqlDbType.DateTimeOffset).Value =
            new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(-5));
        command.Parameters.Add("@Offset", SqlDbType.Int).Value = (page - 1) * pageSize;
        command.Parameters.Add("@PageSize", SqlDbType.Int).Value = pageSize;

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("The applied withholding summary was not returned.");
        var count = reader.GetInt64(0);
        var incomeTax = reader.GetDecimal(1);
        var vat = reader.GetDecimal(2);
        var industryCommerce = reader.GetDecimal(3);
        await reader.NextResultAsync(ct);
        var items = new List<AppliedWithholdingLineView>();
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(4) || reader.IsDBNull(5))
                throw new TaxationValidationException("No se pudo completar el informe: una retención no conserva el documento o tercero de origen. Revisa su integridad antes de usar los totales.");
            items.Add(new AppliedWithholdingLineView(
                reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetDateTimeOffset(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7), reader.GetString(8),
                reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetDecimal(11), reader.GetDecimal(12), reader.GetDecimal(13),
                reader.GetBoolean(14),reader.GetString(15),reader.GetString(16)));
        }
        return new AppliedWithholdingReportView(from, to, page, pageSize, count,
            incomeTax, vat, industryCommerce, items);
    }

    public async Task<IReadOnlySet<string>> GetActiveResponsibilityCodesAsync(CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT Code FROM reference.Options
            WHERE CatalogCode=N'tax-responsibility' AND IsActive=1;
            """, connection);
        var values = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) values.Add(reader.GetString(0).Trim().ToUpperInvariant());
        return values;
    }

    public async Task<IReadOnlyList<WithholdingRule>> ListAsync(
        Guid tenantId, Guid businessId, bool includeInactive, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        return await ListAsync(connection, null, tenantId, businessId, includeInactive, ct);
    }

    internal static async Task<IReadOnlyList<WithholdingRule>> ListAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid tenantId,
        Guid businessId, bool includeInactive, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            WITH versions AS (
              SELECT r.*,ROW_NUMBER() OVER(PARTITION BY r.RuleId ORDER BY r.Version DESC) AS rn
              FROM dbo.WithholdingRules r
              JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId
              WHERE r.BusinessId=@BusinessId AND b.TenantId=@TenantId
            )
            SELECT RuleId,versions.BusinessId,Version,versions.Code,versions.Name,Kind,JurisdictionCode,Rate,MinimumBase,
                   versions.IsActive,DefaultAccountId,SaleAccountId,purchase.Code,purchase.Name,sale.Code,sale.Name
            FROM versions
            LEFT JOIN dbo.AccountingAccounts purchase ON purchase.AccountId=DefaultAccountId AND purchase.TenantId=@TenantId
            LEFT JOIN dbo.AccountingAccounts sale ON sale.AccountId=SaleAccountId AND sale.TenantId=@TenantId
            WHERE rn=1 AND AppliesAutomatically=0 AND (@IncludeInactive=1 OR versions.IsActive=1)
              AND (@IncludeInactive=1 OR NOT EXISTS(
                SELECT 1 FROM (VALUES (N'PurchaseWithholdingKind',DefaultAccountId),
                                      (N'SaleWithholdingKind',SaleAccountId)) accounts(SourceType,AccountId)
                WHERE accounts.AccountId IS NOT NULL AND NOT EXISTS(
                  SELECT 1 FROM dbo.AccountingSourceCategoryMappings mapping
                  JOIN dbo.AccountingConfigurationProfiles profile ON profile.ProfileCode=mapping.ProfileCode
                    AND profile.IsDefault=1 AND profile.IsActive=1
                  CROSS APPLY accounting.PostingAccountEligibility(@TenantId,mapping.Category,accounts.AccountId) ready
                  WHERE mapping.SourceType=accounts.SourceType AND mapping.SourceCode=versions.Kind)))
            ORDER BY Kind,versions.Code;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@IncludeInactive", includeInactive);
        var rules = new List<WithholdingRule>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rules.Add(Read(reader));
        return rules;
    }

    public async Task<WithholdingRule> SaveVersionAsync(
        Guid tenantId, Guid userId, Guid? ruleId, WithholdingRule proposed, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, ct);
        try
        {
            await EnsureScopeAsync(connection, transaction, tenantId, proposed.BusinessId, userId, ct);
            var next = await GetNextVersionAsync(connection, transaction, proposed.BusinessId, proposed.RuleId, ct);
            if (next != proposed.Version || (ruleId is null) != (next == 1))
                throw new TaxationConflictException("La retención cambió. Actualiza el catálogo y revisa los datos.");
            await using var account = new SqlCommand("""
                SELECT COUNT_BIG(*),
                       MAX(CASE WHEN a.AccountId=@Purchase THEN aux.Code END),
                       MAX(CASE WHEN a.AccountId=@Purchase THEN aux.Name END),
                       MAX(CASE WHEN a.AccountId=@Sale THEN aux.Code END),
                       MAX(CASE WHEN a.AccountId=@Sale THEN aux.Name END)
                FROM (VALUES (N'PurchaseWithholdingKind',@Purchase), (N'SaleWithholdingKind',@Sale)) a(SourceType,AccountId)
                JOIN dbo.AccountingSourceCategoryMappings mapping ON mapping.SourceType=a.SourceType AND mapping.SourceCode=@Kind
                JOIN dbo.AccountingConfigurationProfiles profile ON profile.ProfileCode=mapping.ProfileCode
                  AND profile.IsDefault=1 AND profile.IsActive=1
                JOIN dbo.AccountingAccounts aux ON aux.AccountId=a.AccountId AND aux.TenantId=@TenantId
                CROSS APPLY accounting.PostingAccountReadiness(@TenantId,mapping.Category,a.AccountId) eligible
                WHERE a.AccountId IS NOT NULL AND (@City IS NULL OR EXISTS(
                  SELECT 1 FROM dbo.Cities city JOIN dbo.AdministrativeDivisions division
                    ON division.AdministrativeDivisionId=city.AdministrativeDivisionId
                  JOIN dbo.Countries country ON country.CountryId=division.CountryId
                  WHERE city.Code=@City AND country.Code=N'CO' AND country.IsActive=1
                    AND division.IsActive=1 AND city.IsActive=1));
                """, connection, transaction);
            account.Parameters.Add("@Purchase", SqlDbType.UniqueIdentifier).Value = (object?)proposed.PurchaseAccountId ?? DBNull.Value;
            account.Parameters.Add("@Sale", SqlDbType.UniqueIdentifier).Value = (object?)proposed.SaleAccountId ?? DBNull.Value;
            account.Parameters.Add("@City", SqlDbType.NVarChar, 16).Value = (object?)proposed.JurisdictionCode ?? DBNull.Value;
            account.Parameters.AddWithValue("@TenantId", tenantId);
            account.Parameters.AddWithValue("@Kind", proposed.Kind.ToString());
            var expected = (proposed.PurchaseAccountId.HasValue ? 1 : 0) + (proposed.SaleAccountId.HasValue ? 1 : 0);
            WithholdingRule rule;
            await using (var reader = await account.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct) || reader.GetInt64(0) != expected)
                    throw new TaxationValidationException("Revisa el municipio y los auxiliares activos de compra o venta de la retención.");
                rule = proposed with
                {
                    PurchaseAccountCode = reader.IsDBNull(1) ? null : reader.GetString(1),
                    PurchaseAccountName = reader.IsDBNull(2) ? null : reader.GetString(2),
                    SaleAccountCode = reader.IsDBNull(3) ? null : reader.GetString(3),
                    SaleAccountName = reader.IsDBNull(4) ? null : reader.GetString(4)
                };
            }
            await InsertAsync(connection, transaction, rule, userId, ct);
            await EnqueueCustomerSynchronizationAsync(connection, transaction, proposed.BusinessId, null, ct);
            await transaction.CommitAsync(ct);
            return rule;
        }
        catch
        {
            if (transaction.Connection is { State: ConnectionState.Open })
                await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }


    public async Task<CounterpartyTaxProfileView?> GetProfileAsync(
        Guid tenantId, Guid businessId, Guid counterpartyId, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM dbo.Businesses WHERE BusinessId=@BusinessId AND TenantId=@TenantId)
              THROW 51300,'The business is outside the tenant.',1;
            SELECT @BusinessId,CounterpartyId,Responsibilities,JurisdictionCode,UpdatedAt,
              (SELECT Kind,Mode,RuleId FROM dbo.CounterpartyWithholdings
               WHERE TenantId=@TenantId AND CounterpartyId=@CounterpartyId AND BusinessId=@BusinessId ORDER BY Kind FOR JSON PATH)
            FROM dbo.CounterpartyTaxProfiles
            WHERE TenantId=@TenantId AND CounterpartyId=@CounterpartyId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@CounterpartyId", counterpartyId);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new CounterpartyTaxProfileView(
                reader.GetGuid(0), reader.GetGuid(1),
                DeserializeResponsibilities(reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetDateTimeOffset(4), reader.IsDBNull(5) ? [] :
                    JsonSerializer.Deserialize<CounterpartyWithholding[]>(reader.GetString(5)));
        }
        catch (SqlException exception) when (exception.Number == 51300)
        {
            throw new TaxationForbiddenException(exception.Message);
        }
    }

    public async Task<CounterpartyTaxProfileView> SaveProfileAsync(
        Guid tenantId, Guid userId, SaveCounterpartyTaxProfileRequest request,
        CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, ct);
        try
        {
            await EnsureScopeAsync(connection, transaction, tenantId, request.BusinessId, userId, ct);
            var supplier = await EnsureCounterpartyAsync(connection, transaction, tenantId, request.CounterpartyId, ct);
            if (request.Withholdings?.Any(choice => choice.RuleId.HasValue) == true)
            {
                var rules = await ListAsync(connection, transaction, tenantId, request.BusinessId, false, ct);
                if (request.Withholdings.Any(choice => choice.RuleId.HasValue && !rules.Any(rule =>
                    rule.RuleId == choice.RuleId && rule.Kind.ToString() == choice.Kind &&
                    (supplier ? rule.PurchaseAccountId : rule.SaleAccountId).HasValue)))
                    throw new TaxationValidationException("La retención no está activa o no tiene una cuenta para esta operación y sede.");
            }
            var now = timeProvider.GetUtcNow();
            var responsibilities = request.Responsibilities
                .Select(value => value.Trim().ToUpperInvariant())
                .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            await using var command = new SqlCommand("""
                UPDATE dbo.CounterpartyTaxProfiles WITH(UPDLOCK,HOLDLOCK)
                SET Responsibilities=@Responsibilities,JurisdictionCode=@Jurisdiction,
                    UpdatedAt=@Now,UpdatedByUserId=@UserId
                WHERE TenantId=@TenantId AND CounterpartyId=@CounterpartyId;
                IF @@ROWCOUNT=0
                  INSERT dbo.CounterpartyTaxProfiles
                    (TenantId,CounterpartyId,Responsibilities,JurisdictionCode,UpdatedAt,UpdatedByUserId)
                  VALUES(@TenantId,@CounterpartyId,@Responsibilities,@Jurisdiction,@Now,@UserId);
                IF @Choices IS NOT NULL
                BEGIN
                  DELETE dbo.CounterpartyWithholdings
                    WHERE TenantId=@TenantId AND CounterpartyId=@CounterpartyId AND BusinessId=@BusinessId;
                  INSERT dbo.CounterpartyWithholdings(TenantId,CounterpartyId,BusinessId,Kind,Mode,RuleId)
                    SELECT @TenantId,@CounterpartyId,@BusinessId,Kind,Mode,RuleId FROM OPENJSON(@Choices)
                    WITH(Kind nvarchar(32),Mode nvarchar(32),RuleId uniqueidentifier);
                END;
                SELECT Kind,Mode,RuleId FROM dbo.CounterpartyWithholdings
                  WHERE TenantId=@TenantId AND CounterpartyId=@CounterpartyId AND BusinessId=@BusinessId ORDER BY Kind;
                """, connection, transaction);
            command.Parameters.AddWithValue("@TenantId", tenantId);
            command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
            command.Parameters.AddWithValue("@CounterpartyId", request.CounterpartyId);
            command.Parameters.AddWithValue("@Responsibilities", JsonSerializer.Serialize(responsibilities));
            command.Parameters.AddWithValue("@Jurisdiction", (object?)request.JurisdictionCode ?? DBNull.Value);
            command.Parameters.AddWithValue("@Now", now);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.Add("@Choices", SqlDbType.NVarChar, -1).Value = request.Withholdings is null
                ? DBNull.Value : JsonSerializer.Serialize(request.Withholdings);
            var choices = new List<CounterpartyWithholding>();
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    choices.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
            await EnqueueCustomerSynchronizationAsync(
                connection, transaction, request.BusinessId, request.CounterpartyId, ct);
            await transaction.CommitAsync(ct);
            return new CounterpartyTaxProfileView(
                request.BusinessId, request.CounterpartyId, responsibilities,
                request.JurisdictionCode, now, choices);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
    private static async Task EnsureScopeAsync(
        SqlConnection connection, SqlTransaction transaction, Guid tenantId, Guid businessId,
        Guid userId, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM dbo.Businesses WHERE BusinessId=@BusinessId AND TenantId=@TenantId)
              THROW 51301,'The business is outside the tenant.',1;
            IF NOT EXISTS(SELECT 1 FROM dbo.AppUsers WHERE UserId=@UserId AND TenantId=@TenantId)
              THROW 51302,'The user is outside the tenant.',1;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@UserId", userId);
        try { await command.ExecuteNonQueryAsync(ct); }
        catch (SqlException exception) when (exception.Number is 51301 or 51302)
        { throw new TaxationForbiddenException(exception.Message); }
    }

    private static async Task<bool> EnsureCounterpartyAsync(
        SqlConnection connection, SqlTransaction transaction, Guid tenantId,
        Guid counterpartyId, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            IF NOT EXISTS(
              SELECT 1 FROM dbo.Suppliers
              WHERE SupplierId=@CounterpartyId AND TenantId=@TenantId
              UNION ALL
              SELECT 1 FROM dbo.Customers
              WHERE CustomerId=@CounterpartyId AND TenantId=@TenantId)
              THROW 51303,'The counterparty is outside the tenant.',1;
            SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.Suppliers WHERE SupplierId=@CounterpartyId
              AND TenantId=@TenantId) THEN 1 ELSE 0 END;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@CounterpartyId", counterpartyId);
        try { return (int)(await command.ExecuteScalarAsync(ct))! == 1; }
        catch (SqlException exception) when (exception.Number == 51303)
        { throw new TaxationForbiddenException(exception.Message); }
    }


    private static async Task<int> GetNextVersionAsync(
        SqlConnection connection, SqlTransaction transaction, Guid businessId, Guid ruleId,
        CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            SELECT COALESCE(MAX(Version),0)+1 FROM dbo.WithholdingRules WITH(UPDLOCK,HOLDLOCK)
            WHERE RuleId=@RuleId AND BusinessId=@BusinessId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@RuleId", ruleId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    private static async Task EnqueueCustomerSynchronizationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        Guid? customerId,
        CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            DECLARE @TenantId uniqueidentifier=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
            DECLARE @IsCustomer bit=CASE WHEN EXISTS(
              SELECT 1 FROM dbo.Customers WHERE CustomerId=@CustomerId AND TenantId=@TenantId)
              THEN 1 ELSE 0 END;
            INSERT dbo.PosSynchronizationOutboxMessages
              (NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt,
               EntityType,EntityId,ChangeKind)
            SELECT NEWID(),business.BusinessId,
                   CASE WHEN @IsCustomer=1 THEN N'Customers' ELSE N'Configuration' END,
                   ISNULL(latest.CursorValue,0)+1,SYSDATETIMEOFFSET(),
                   CASE WHEN @IsCustomer=1 THEN N'Customer' ELSE N'WithholdingRules' END,
                   CASE WHEN @IsCustomer=1 THEN @CustomerId ELSE NULL END,N'Upsert'
            FROM dbo.Businesses business
            OUTER APPLY
            (
              SELECT MAX(AvailableThroughCursor) CursorValue
              FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
              WHERE BusinessId=business.BusinessId
                AND Stream=CASE WHEN @IsCustomer=1 THEN N'Customers' ELSE N'Configuration' END
            ) latest
            WHERE business.TenantId=@TenantId AND business.IsActive=1
              AND (@CustomerId IS NOT NULL OR business.BusinessId=@BusinessId);
            """, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@CustomerId", (object?)customerId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task InsertAsync(
        SqlConnection connection, SqlTransaction transaction, WithholdingRule rule, Guid userId,
        CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            INSERT dbo.WithholdingRules
              (RuleId,Version,BusinessId,Code,Name,Kind,Direction,Moment,BaseKind,ConceptCode,
               JurisdictionCode,Rate,MinimumBase,RequiredResponsibilities,EffectiveFrom,
               EffectiveTo,IsActive,AppliesAutomatically,DefaultAccountId,SaleAccountId,CreatedAt,CreatedByUserId)
            VALUES(@RuleId,@Version,@BusinessId,@Code,@Name,@Kind,
               CASE WHEN @AccountId IS NULL THEN N'Sale' ELSE N'Purchase' END,N'Accrual',@BaseKind,NULL,
               @Jurisdiction,@Rate,@Minimum,N'[]',CAST(@Now AS date),NULL,@Active,0,@AccountId,@SaleAccountId,@Now,@UserId);
            """, connection, transaction);
        command.Parameters.AddWithValue("@RuleId", rule.RuleId);
        command.Parameters.AddWithValue("@Version", rule.Version);
        command.Parameters.AddWithValue("@BusinessId", rule.BusinessId);
        command.Parameters.AddWithValue("@Code", rule.Code);
        command.Parameters.AddWithValue("@Name", rule.Name);
        command.Parameters.AddWithValue("@Kind", rule.Kind.ToString());
        command.Parameters.AddWithValue("@BaseKind", rule.BaseKind.ToString());
        command.Parameters.AddWithValue("@Jurisdiction", (object?)rule.JurisdictionCode ?? DBNull.Value);
        command.Parameters.AddWithValue("@Rate", rule.Rate);
        command.Parameters.AddWithValue("@Minimum", rule.MinimumBase);
        command.Parameters.AddWithValue("@Active", rule.IsActive);
        command.Parameters.Add("@AccountId", SqlDbType.UniqueIdentifier).Value = (object?)rule.PurchaseAccountId ?? DBNull.Value;
        command.Parameters.Add("@SaleAccountId", SqlDbType.UniqueIdentifier).Value = (object?)rule.SaleAccountId ?? DBNull.Value;
        command.Parameters.AddWithValue("@Now", timeProvider.GetUtcNow());
        command.Parameters.AddWithValue("@UserId", userId);
        try { await command.ExecuteNonQueryAsync(ct); }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        { throw new TaxationConflictException("Ya existe una regla de retención con ese código y versión."); }
    }

    internal static WithholdingRule Read(SqlDataReader reader) => WithholdingRule.Create(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3),
        reader.GetString(4), Enum.Parse<WithholdingKind>(reader.GetString(5)),
        reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetDecimal(7), reader.GetDecimal(8),
        reader.GetBoolean(9), reader.IsDBNull(10) ? null : reader.GetGuid(10),
        reader.IsDBNull(11) ? null : reader.GetGuid(11)) with
        {
            PurchaseAccountCode = reader.IsDBNull(12) ? null : reader.GetString(12),
            PurchaseAccountName = reader.IsDBNull(13) ? null : reader.GetString(13),
            SaleAccountCode = reader.IsDBNull(14) ? null : reader.GetString(14),
            SaleAccountName = reader.IsDBNull(15) ? null : reader.GetString(15)
        };

    private static IReadOnlyList<string> DeserializeResponsibilities(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<string[]>(json) ?? [];
}
