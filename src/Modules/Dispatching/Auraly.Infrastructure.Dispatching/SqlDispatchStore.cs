using System.Data;
using Auraly.Application.Dispatching;
using Auraly.BuildingBlocks.Infrastructure.Persistence;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.Contracts.Dispatching;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Dispatching;

public sealed class SqlDispatchStore(DispatchingSqlConnectionFactory connections, IOperationalDocumentNumberAllocator numbers) : IDispatchStore
{
    // Shared by candidate selection and locked assignment. Accepted returns
    // reserve merchandise immediately, including those still being processed.
    private const string SaleReturnBalanceSql = """
        OUTER APPLY(SELECT COALESCE(SUM(returned.TotalAmount),0) Total,
          COALESCE(SUM(CASE WHEN returned.EconomicResolution=N'CustomerCredit' THEN returned.TotalAmount
            WHEN returned.EconomicResolution=N'ReverseUncollected' THEN returned.ReceivableReversalAmount ELSE 0 END),0) Credit
          FROM dbo.SalesReturns returned WHERE returned.OriginalDocumentId=s.DocumentId) priorReturns
        CROSS APPLY(SELECT s.PayableAmount-priorReturns.Total Total,
          CASE WHEN s.CreditAmount-priorReturns.Credit<0 THEN CONVERT(decimal(19,4),0)
            WHEN s.CreditAmount-priorReturns.Credit>s.PayableAmount-priorReturns.Total THEN s.PayableAmount-priorReturns.Total
            ELSE s.CreditAmount-priorReturns.Credit END Credit) remaining
        """;
    private const string RestaurantDeliverySql = """
        LEFT JOIN dbo.OrderInvoiceLinks link ON link.DocumentId=s.DocumentId AND link.BusinessId=@BusinessId
        LEFT JOIN dbo.Orders delivery ON delivery.OrderId=link.OrderId AND delivery.BusinessId=link.BusinessId
          AND delivery.Source=3 AND delivery.RestaurantOrderMode='Delivery'
        """;
    private const string EligibleDriver = """
        u.TenantId=@TenantId AND u.IsActive=1 AND EXISTS (
          SELECT 1 FROM dbo.UserRoles ur
          JOIN dbo.AppRoles role ON role.RoleId=ur.RoleId AND role.IsActive=1 AND (role.TenantId=@TenantId OR role.TenantId IS NULL)
          JOIN dbo.RolePermissions rp ON rp.RoleId=ur.RoleId
          JOIN dbo.Permissions p ON p.PermissionId=rp.PermissionId
          WHERE ur.UserId=u.UserId AND (ur.BusinessId=@BusinessId OR ur.BusinessId IS NULL)
            AND p.Resource=N'dispatches.delivery.execute')
        """;

    public async Task<DispatchPage> PageAsync(DispatchActorIdentity actor, DispatchQuery query, CancellationToken ct)
    {
        await using var connection = connections.Create(); await connection.OpenAsync(ct);
        const string source = """
          FROM dbo.Dispatches d
          WHERE d.TenantId=@TenantId AND d.BusinessId=@BusinessId
            AND ((@ExecuteDeliveries=1 AND d.DriverUserId=@UserId AND d.Status IN(N'Released',N'InDelivery',N'PendingSettlement',N'SettlementProcessing',N'SettlementAttention',N'Closed')) OR (@Mine=0 AND (@ReadAll=1 OR @Settle=1)))
            AND (@Status IS NULL OR d.Status=@Status OR (@Status=N'Prepared' AND d.Status IN(N'Draft',N'InVerification',N'Verified')))
            AND (@From IS NULL OR d.ScheduledDate>=@From) AND (@To IS NULL OR d.ScheduledDate<=@To)
            AND (@Search IS NULL OR d.DispatchNumber LIKE '%'+@Search+'%' OR d.DriverName LIKE '%'+@Search+'%' OR d.VehiclePlate LIKE '%'+@Search+'%'
                 OR EXISTS(SELECT 1 FROM dbo.DispatchSourceDocuments sd WHERE sd.DispatchId=d.DispatchId AND (sd.DocumentNumberSnapshot LIKE '%'+@Search+'%' OR sd.CustomerNameSnapshot LIKE '%'+@Search+'%')))
        """;
        var separator=query.OrderBy.LastIndexOf('-');
        if(separator<1 || query.OrderBy[(separator+1)..] is not ("asc" or "desc"))
            throw new DispatchValidationException("El orden del despacho no es válido.");
        var sortKey=query.OrderBy[..separator];
        var column=sortKey switch {
            "number"=>"d.DispatchNumber", "scheduled"=>"d.ScheduledDate", "driver"=>"d.DriverName",
            "documents"=>"docs.DocumentCount", "status"=>"d.Status",
            _=>throw new DispatchValidationException("El orden del despacho no es válido.")};
        var order=column+(query.OrderBy.EndsWith("-asc",StringComparison.Ordinal)?" ASC":" DESC")+",d.DispatchId";
        const string aggregates="""
          OUTER APPLY(SELECT COUNT(*) DocumentCount FROM dbo.DispatchSourceDocuments x WHERE x.DispatchId=d.DispatchId) docs
          OUTER APPLY(SELECT COUNT(*) LineCount,COALESCE(SUM(AssignedQuantity),0) Expected,COALESCE(SUM(VerifiedQuantity),0) Verified,COALESCE(SUM(ShortageQuantity),0) Shortage FROM dbo.DispatchLines x WHERE x.DispatchId=d.DispatchId) lines
          """;
        const string selection="d.DispatchId,d.DispatchNumber,d.ScheduledDate,d.DriverName,d.VehiclePlate,d.Status,docs.DocumentCount,lines.LineCount,lines.Expected,lines.Verified,lines.Shortage,d.UpdatedAt,d.RowVersion";
        await using var count = new SqlCommand("SELECT COUNT(*) "+source, connection); AddQuery(count, actor, query);
        var total = Convert.ToInt32(await count.ExecuteScalarAsync(ct));
        // Only aggregate the full filtered set when the aggregate itself defines the order.
        // For header columns, limit the canonical dispatch rows first.
        var sql=sortKey=="documents"
            ?"SELECT "+selection+source.Replace("FROM dbo.Dispatches d","FROM dbo.Dispatches d\n"+aggregates,StringComparison.Ordinal)+" ORDER BY "+order+" OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;"
            :"WITH page AS(SELECT d.* "+source+" ORDER BY "+order+" OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY) SELECT "+selection+" FROM page d "+aggregates+" ORDER BY "+order+";";
        await using var command = new SqlCommand(sql,connection);
        AddQuery(command, actor, query); command.Parameters.AddWithValue("@Skip",(query.Page-1)*query.PageSize); command.Parameters.AddWithValue("@Take",query.PageSize);
        var items=new List<DispatchListItem>(); await using var reader=await command.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct)) items.Add(new(reader.GetGuid(0),reader.GetString(1),DateOnly.FromDateTime(reader.GetDateTime(2)),reader.GetString(3),NullableString(reader,4),reader.GetString(5),reader.GetInt32(6),reader.GetInt32(7),reader.GetDecimal(8),reader.GetDecimal(9),reader.GetDecimal(10),reader.GetDateTimeOffset(11),Version(reader,12)));
        return new(items,query.Page,query.PageSize,total,total==0?0:(int)Math.Ceiling(total/(decimal)query.PageSize));
    }

    private const string CandidateCustomerNameSql =
        "COALESCE(NULLIF(p.DisplayName,N''),NULLIF(p.LegalName,N''),CASE WHEN s.CustomerId IS NULL THEN N'Consumidor final' END,s.CustomerIdentification)";
    private const string CandidateSellerNameSql =
        "COALESCE(NULLIF(s.SellerNameSnapshot,N''),NULLIF(CONCAT(seller.FirstName,N' ',seller.LastName),N' '),N'Sin vendedor')";

    private static string CandidateSourceSql(int dateRangeVersion)
    {
        var dates = dateRangeVersion == 2
            ? "AND s.IssuedAt>=@From AND s.IssuedAt<@To"
            : "AND (@From IS NULL OR CAST(s.IssuedAt AS date)>=@From) AND (@To IS NULL OR CAST(s.IssuedAt AS date)<=@To)";
        return $"""
          FROM dbo.SalesDocuments s
          JOIN dbo.Businesses business ON business.BusinessId=s.BusinessId AND business.TenantId=@TenantId
          JOIN dbo.Warehouses w ON w.WarehouseId=s.WarehouseId AND w.BusinessId=s.BusinessId
          LEFT JOIN dbo.Customers c ON c.CustomerId=s.CustomerId
          LEFT JOIN dbo.Parties p ON p.PartyId=c.PartyId
          {SaleReturnBalanceSql}
          WHERE s.BusinessId=@BusinessId AND s.ProcessingStatus=N'Completed' AND s.DocumentType IN(N'SalesInvoice',N'SalesReceipt')
            AND remaining.Total>0 AND EXISTS(SELECT 1 FROM dbo.SalesDocumentLines line
              WHERE line.DocumentId=s.DocumentId AND line.Quantity>COALESCE((SELECT SUM(returned.Quantity)
                FROM dbo.SalesReturnLines returned WHERE returned.OriginalDocumentId=line.DocumentId
                  AND returned.OriginalLineNumber=line.LineNumber),0))
            AND (@DocumentType IS NULL OR s.DocumentType=@DocumentType) AND (@WarehouseId IS NULL OR s.WarehouseId=@WarehouseId)
            AND (@SellerId IS NULL OR s.SellerIdSnapshot=@SellerId) AND (@CustomerId IS NULL OR s.CustomerId=@CustomerId)
            AND (@RouteId IS NULL OR EXISTS(SELECT 1 FROM dbo.SalesRouteStops stop
              JOIN dbo.SalesRoutes route ON route.RouteId=stop.RouteId AND route.BusinessId=@BusinessId AND route.IsActive=1
              WHERE stop.RouteId=@RouteId AND stop.PartySiteId=s.CustomerPartySiteId AND stop.IsActive=1))
            {dates}
            AND (@Search IS NULL OR s.DocumentNumber LIKE '%'+@Search+'%' OR s.FiscalNumber LIKE '%'+@Search+'%'
              OR s.CustomerIdentification LIKE '%'+@Search+'%' OR p.DisplayName LIKE '%'+@Search+'%')
            AND NOT EXISTS(SELECT 1 FROM dbo.DispatchSourceDocuments ds INNER JOIN dbo.Dispatches d ON d.DispatchId=ds.DispatchId WHERE ds.SourceDocumentId=s.DocumentId AND d.Status<>N'Cancelled')
          """;
    }

    public async Task<DispatchCandidatePage> CandidatesAsync(DispatchActorIdentity actor, DispatchCandidateQuery query, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        var source = CandidateSourceSql(query.DateRangeVersion);
        await using var command = new SqlCommand($"""
          SELECT COUNT(*) {source};
          WITH Selected AS (
            SELECT s.DocumentId,s.DocumentType,s.DocumentNumber,s.FiscalNumber,s.IssuedAt,s.WarehouseId,w.Name WarehouseName,
              s.CustomerId,{CandidateCustomerNameSql} CustomerName,p.PartyId,s.SellerNameSnapshot,s.SoldByUserId,remaining.Total PayableAmount
            {source}
            ORDER BY s.IssuedAt DESC,s.DocumentNumber,s.DocumentId OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY
          )
          SELECT s.DocumentId,s.DocumentType,s.DocumentNumber,s.IssuedAt,s.WarehouseId,s.WarehouseName,
            s.CustomerId,COALESCE(delivery.CustomerNameSnapshot,s.CustomerName),COALESCE(delivery.DeliveryAddressSnapshot,address.AddressLine),
            {CandidateSellerNameSql},
            lines.LineCount,lines.Quantity,s.PayableAmount,s.FiscalNumber
          FROM Selected s
          LEFT JOIN dbo.AppUsers seller ON seller.UserId=s.SoldByUserId
          {RestaurantDeliverySql}
          OUTER APPLY(SELECT TOP(1) site.AddressLine FROM dbo.PartySites site WHERE site.PartyId=s.PartyId AND site.IsActive=1 ORDER BY site.IsPrimary DESC,site.CreatedAt,site.PartySiteId) address
          CROSS APPLY(SELECT COUNT(*) LineCount,COALESCE(SUM(l.Quantity-COALESCE(returned.Quantity,0)),0) Quantity
            FROM dbo.SalesDocumentLines l OUTER APPLY(SELECT SUM(prior.Quantity) Quantity FROM dbo.SalesReturnLines prior
              WHERE prior.OriginalDocumentId=l.DocumentId AND prior.OriginalLineNumber=l.LineNumber) returned
            WHERE l.DocumentId=s.DocumentId AND l.Quantity>COALESCE(returned.Quantity,0)) lines
          ORDER BY s.IssuedAt DESC,s.DocumentNumber,s.DocumentId;
          """, connection);
        await BindCandidateFiltersAsync(command, actor, query, ct);
        command.Parameters.AddWithValue("@Skip", checked((query.Page - 1) * query.PageSize));
        command.Parameters.AddWithValue("@Take", query.PageSize);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var total = reader.GetInt32(0);
        await reader.NextResultAsync(ct);
        var items = new List<DispatchCandidateDocument>();
        while (await reader.ReadAsync(ct)) items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
            reader.GetDateTimeOffset(3), reader.GetGuid(4), reader.GetString(5), NullableGuid(reader, 6), reader.GetString(7),
            NullableString(reader, 8), reader.GetString(9), reader.GetInt32(10), reader.GetDecimal(11), reader.GetDecimal(12)){FiscalNumber=NullableString(reader,13)});
        return new(items, query.Page, query.PageSize, total, total == 0 ? 0 : (int)Math.Ceiling(total / (decimal)query.PageSize));
    }

    public async Task<IReadOnlyCollection<DispatchCandidateSelectionItem>> CandidateSelectionAsync(
        DispatchActorIdentity actor, DispatchCandidateQuery query, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand($"""
          WITH Selected AS (
            SELECT TOP (@Limit) s.DocumentId,s.DocumentNumber,s.FiscalNumber,s.IssuedAt,
              {CandidateCustomerNameSql} CustomerName,s.SellerNameSnapshot,s.SoldByUserId,remaining.Total
            {CandidateSourceSql(query.DateRangeVersion)}
            ORDER BY s.IssuedAt DESC,s.DocumentNumber,s.DocumentId
          )
          SELECT s.DocumentId,s.DocumentNumber,s.FiscalNumber,COALESCE(delivery.CustomerNameSnapshot,s.CustomerName),
            {CandidateSellerNameSql},s.IssuedAt,s.Total
          FROM Selected s
          LEFT JOIN dbo.AppUsers seller ON seller.UserId=s.SoldByUserId
          {RestaurantDeliverySql}
          ORDER BY s.IssuedAt DESC,s.DocumentNumber,s.DocumentId;
          """, connection);
        await BindCandidateFiltersAsync(command, actor, query, ct);
        command.Parameters.AddWithValue("@Limit", DispatchLimits.MaximumDocuments + 1);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var selected = new List<DispatchCandidateSelectionItem>();
        while (await reader.ReadAsync(ct))
        {
            if (selected.Count == DispatchLimits.MaximumDocuments)
                throw new DispatchValidationException($"La búsqueda supera el máximo de {DispatchLimits.MaximumDocuments} documentos por despacho. Acota los filtros.");
            selected.Add(new(reader.GetGuid(0), reader.GetString(1), NullableString(reader, 2), reader.GetString(3),
                reader.GetString(4), reader.GetDateTimeOffset(5), reader.GetDecimal(6)));
        }
        return selected;
    }

    private static async Task BindCandidateFiltersAsync(SqlCommand command, DispatchActorIdentity actor, DispatchCandidateQuery query, CancellationToken ct)
    {
        Scope(command, actor);
        command.Parameters.AddWithValue("@Search", (object?)query.Search ?? DBNull.Value);
        command.Parameters.AddWithValue("@DocumentType", (object?)query.DocumentType ?? DBNull.Value);
        command.Parameters.Add("@WarehouseId", SqlDbType.UniqueIdentifier).Value = (object?)query.WarehouseId ?? DBNull.Value;
        command.Parameters.Add("@RouteId", SqlDbType.UniqueIdentifier).Value = (object?)query.RouteId ?? DBNull.Value;
        command.Parameters.Add("@SellerId", SqlDbType.UniqueIdentifier).Value = (object?)query.SellerId ?? DBNull.Value;
        command.Parameters.Add("@CustomerId", SqlDbType.UniqueIdentifier).Value = (object?)query.CustomerId ?? DBNull.Value;
        if (query.DateRangeVersion == 2)
        {
            if (!await SqlBusinessLocalDates.BindSourceDateRangeAsync(command, actor.TenantId, actor.BusinessId,
                    query.From, query.To, 2, ct))
                throw new DispatchForbiddenException("La sede no pertenece al contexto autorizado.");
        }
        else
        {
            command.Parameters.AddWithValue("@From", query.From.HasValue ? query.From.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value);
            command.Parameters.AddWithValue("@To", query.To.HasValue ? query.To.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value);
        }
    }

    private sealed record DispatchPaymentFormName(string Name);

    public async Task<DispatchDetail?> GetAsync(DispatchActorIdentity actor, Guid dispatchId, CancellationToken ct, DispatchDetailQuery? query = null)
    {
        await using var connection=connections.Create(); await connection.OpenAsync(ct);
        query ??= new();
        const string documentFilter = """
            (@DocumentSearch IS NULL OR source.DocumentNumberSnapshot LIKE N'%'+@DocumentSearch+N'%'
              OR source.CustomerNameSnapshot LIKE N'%'+@DocumentSearch+N'%'
              OR EXISTS(SELECT 1 FROM dbo.SalesDocuments sale WHERE sale.DocumentId=source.SourceDocumentId
                AND sale.BusinessId=@BusinessId AND sale.FiscalNumber LIKE N'%'+@DocumentSearch+N'%'))
            """;
        await using var header=new SqlCommand($"""
          SELECT d.DispatchId,d.BusinessId,d.DispatchNumber,d.ScheduledDate,d.DriverName,d.VehiclePlate,d.RouteId,r.Name,d.Notes,d.Status,d.CreatedAt,d.UpdatedAt,d.RowVersion,
            docs.Total,lines.Total,lines.Expected,lines.Verified,lines.Shortage,lines.Pending,
            CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM dispatch.Closures closure WHERE closure.DispatchId=d.DispatchId) THEN 1 ELSE 0 END),
            CASE WHEN @DocumentSearch IS NULL THEN docs.Total ELSE
              (SELECT COUNT(*) FROM dbo.DispatchSourceDocuments source WHERE source.DispatchId=d.DispatchId AND {documentFilter}) END,
            expenses.Total,expenses.Pending
          FROM dbo.Dispatches d LEFT JOIN dbo.SalesRoutes r ON r.RouteId=d.RouteId
          CROSS APPLY(SELECT COUNT(*) Total FROM dbo.DispatchSourceDocuments WHERE DispatchId=d.DispatchId) docs
          CROSS APPLY(SELECT COUNT(*) Total,COALESCE(SUM(AssignedQuantity),0) Expected,COALESCE(SUM(VerifiedQuantity),0) Verified,
            COALESCE(SUM(ShortageQuantity),0) Shortage,COUNT(CASE WHEN AssignedQuantity<>VerifiedQuantity+ShortageQuantity THEN 1 END) Pending
            FROM dbo.DispatchLines WHERE DispatchId=d.DispatchId) lines
          CROSS APPLY(SELECT COALESCE(SUM(Amount),0) Total,COUNT(CASE WHEN ApprovalStatus=N'Pending' THEN 1 END) Pending
            FROM dbo.DispatchExpenses WHERE DispatchId=d.DispatchId AND BusinessId=d.BusinessId AND @Settle=1) expenses
          WHERE d.DispatchId=@Id AND d.TenantId=@TenantId AND d.BusinessId=@BusinessId AND (@ReadAll=1 OR @Settle=1 OR (@ExecuteDeliveries=1 AND d.DriverUserId=@UserId AND d.Status IN(N'Released',N'InDelivery',N'PendingSettlement',N'SettlementProcessing',N'SettlementAttention',N'Closed')))
        """,connection); Identity(header,actor,dispatchId);
        header.Parameters.Add("@DocumentSearch", SqlDbType.NVarChar, 160).Value = (object?)query.DocumentSearch ?? DBNull.Value;
        int documentMatchCount,pendingExpenseCount;
        decimal expenseTotal;
        DispatchMutationResult summary; Guid business; string number,driver,status,version; DateOnly date; string? plate,routeName,notes; Guid? routeId; DateTimeOffset created,updated;
        await using(var reader=await header.ExecuteReaderAsync(ct)) {
          if(!await reader.ReadAsync(ct)) return null;
          business=reader.GetGuid(1);number=reader.GetString(2);date=DateOnly.FromDateTime(reader.GetDateTime(3));
          driver=reader.GetString(4);plate=NullableString(reader,5);routeId=NullableGuid(reader,6);routeName=NullableString(reader,7);
          notes=NullableString(reader,8);status=reader.GetString(9);created=reader.GetDateTimeOffset(10);updated=reader.GetDateTimeOffset(11);version=Version(reader,12);
          documentMatchCount=reader.GetInt32(20);
          expenseTotal=reader.GetDecimal(21);pendingExpenseCount=reader.GetInt32(22);
          summary=new(dispatchId,number,status,reader.GetInt32(13),reader.GetInt32(14),reader.GetDecimal(15),reader.GetDecimal(16),reader.GetDecimal(17),version,PendingLineCount:reader.GetInt32(18),HasClosure:reader.GetBoolean(19));
        }
        var documents=new List<DispatchDocumentDetail>();
        await using(var command=new SqlCommand($"""

              SELECT source.DispatchSourceDocumentId,source.SourceDocumentId,source.SourceDocumentType,source.DocumentNumberSnapshot,
                source.CustomerId,source.CustomerNameSnapshot,source.DeliveryAddressSnapshot,source.SellerNameSnapshot,source.DocumentTotalSnapshot,source.Status
              INTO #DispatchFormPage FROM dbo.DispatchSourceDocuments source WHERE source.DispatchId=@Id AND {documentFilter}
              ORDER BY source.DocumentNumberSnapshot,source.SourceDocumentId OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            {BilledFormsSql}
            SELECT payment.DispatchDeliveryPaymentId INTO #DispatchFormPaymentIds
            FROM #DispatchFormPage page
            JOIN dbo.DispatchDeliveryPayments payment ON payment.DispatchSourceDocumentId=page.DispatchSourceDocumentId AND payment.DispatchId=@Id
            WHERE payment.ApplicationType=N'InvoicePayment' OR
              (payment.ApplicationType=N'CreditAdvance' AND NOT EXISTS (
                 SELECT 1 FROM #BillingCreditCollections paid WHERE paid.DocumentId=page.SourceDocumentId AND paid.FullyPaid=1));

            CREATE TABLE #DispatchRecordedForms(DispatchSourceDocumentId uniqueidentifier NOT NULL,
              Name nvarchar(160) COLLATE DATABASE_DEFAULT NULL);
            -- Both the flag and the names read the same results. Only expand
            -- EffectivePayments if there is an eligible payment on the page.
            IF EXISTS(SELECT 1 FROM #DispatchFormPaymentIds)
              INSERT #DispatchRecordedForms(DispatchSourceDocumentId,Name)
              SELECT DISTINCT payment.DispatchSourceDocumentId,COALESCE(payment.FormName,
                CASE payment.MethodCode WHEN N'Cash' THEN N'Efectivo' WHEN N'Transfer' THEN N'Transferencia'
                  WHEN N'Deposit' THEN N'Consignación'
                  WHEN N'DebitCard' THEN N'Tarjeta débito' WHEN N'CreditCard' THEN N'Tarjeta crédito' END)
              FROM #DispatchFormPaymentIds eligible
              JOIN dispatch.EffectivePayments(@Id) payment ON payment.PaymentId=eligible.DispatchDeliveryPaymentId;

            SELECT source.DispatchSourceDocumentId,source.SourceDocumentId,source.SourceDocumentType,source.DocumentNumberSnapshot,
              source.CustomerId,source.CustomerNameSnapshot,source.DeliveryAddressSnapshot,source.SellerNameSnapshot,source.DocumentTotalSnapshot,source.Status,
              sale.WarehouseId,warehouse.Name,sale.FiscalNumber,sale.IssuedAt,
              CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM #DispatchRecordedForms forms WHERE forms.DispatchSourceDocumentId=source.DispatchSourceDocumentId) THEN 1 ELSE 0 END),
              (SELECT Name FROM #DispatchRecordedForms forms WHERE forms.DispatchSourceDocumentId=source.DispatchSourceDocumentId AND Name IS NOT NULL ORDER BY Name FOR JSON PATH),
              (SELECT DISTINCT Name FROM #BilledForms WHERE DocumentId=sale.DocumentId ORDER BY Name FOR JSON PATH),
              (SELECT DISTINCT Name FROM #BilledForms WHERE DocumentId=sale.DocumentId AND CashSession=1 ORDER BY Name FOR JSON PATH),
              COALESCE(delivery.ReturnTotal,0),sale.CreditAmount
            FROM #DispatchFormPage source
            JOIN dbo.SalesDocuments sale ON sale.DocumentId=source.SourceDocumentId AND sale.BusinessId=@BusinessId
            JOIN dbo.Warehouses warehouse ON warehouse.WarehouseId=sale.WarehouseId AND warehouse.BusinessId=sale.BusinessId
            LEFT JOIN dbo.DispatchDeliveryEvents delivery ON delivery.DispatchSourceDocumentId=source.DispatchSourceDocumentId AND delivery.IsCurrent=1
            ORDER BY source.DocumentNumberSnapshot,source.SourceDocumentId
            """,connection))
        { command.Parameters.AddWithValue("@Id",dispatchId);command.Parameters.AddWithValue("@BusinessId",actor.BusinessId);command.Parameters.AddWithValue("@Skip",(query.DocumentPage-1)*query.DocumentPageSize);command.Parameters.AddWithValue("@Take",query.DocumentPageSize);
          command.Parameters.AddWithValue("@TenantId",actor.TenantId);
          command.Parameters.Add("@DocumentSearch", SqlDbType.NVarChar, 160).Value = (object?)query.DocumentSearch ?? DBNull.Value;
          await using var reader=await command.ExecuteReaderAsync(ct);
          while(await reader.ReadAsync(ct))
          {
              var hasRecordedPayment=reader.GetBoolean(14);
              var cashForms=ReadPaymentForms(reader,17);
              var issuedForms=ReadPaymentForms(reader,16);
              var paymentForms=hasRecordedPayment
                  ? ReadPaymentForms(reader,15).Union(cashForms).Order().ToArray()
                  : issuedForms;
              documents.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetString(2),reader.GetString(3),
                  NullableGuid(reader,4),reader.GetString(5),NullableString(reader,6),reader.GetString(7),reader.GetDecimal(8),
                  reader.GetString(9),reader.GetGuid(10),reader.GetString(11)) {
                  FiscalNumber=NullableString(reader,12), IssuedAt=reader.GetDateTimeOffset(13), HasRecordedPayment=hasRecordedPayment,
                  PaymentForms=paymentForms, IssuedPaymentForms=issuedForms, CashSessionPaymentForms=cashForms, ReturnTotal=reader.GetDecimal(18),
                  CreditAmount=reader.GetDecimal(19)
              });
          }
        }
        var lines=new List<DispatchLineDetail>();
        var shortages=new List<DispatchShortageDetail>();
        if (query.IncludeLines)
        {
            await using(var command=new SqlCommand("SELECT DispatchLineId,DispatchSourceDocumentId,SourceLineNumber,ProductId,ProductCodeSnapshot,DescriptionSnapshot,AssignedQuantity,VerifiedQuantity,ShortageQuantity,Status,RowVersion FROM dbo.DispatchLines WHERE DispatchId=@Id ORDER BY DescriptionSnapshot,SourceLineNumber,DispatchLineId OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",connection))
            { command.Parameters.AddWithValue("@Id",dispatchId);command.Parameters.AddWithValue("@Skip",(query.LinePage-1)*query.LinePageSize);command.Parameters.AddWithValue("@Take",query.LinePageSize); await using var reader=await command.ExecuteReaderAsync(ct); while(await reader.ReadAsync(ct)) lines.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetInt32(2),reader.GetGuid(3),reader.GetString(4),reader.GetString(5),reader.GetDecimal(6),reader.GetDecimal(7),reader.GetDecimal(8),reader.GetString(9),Version(reader,10))); }
            await using(var command=new SqlCommand("SELECT sh.DispatchShortageId,sh.DispatchLineId,sh.ProductId,l.ProductCodeSnapshot,l.DescriptionSnapshot,sh.Quantity,sh.Reason,sh.Notes,sh.CreatedAt FROM dbo.DispatchShortages sh INNER JOIN dbo.DispatchLines l ON l.DispatchLineId=sh.DispatchLineId WHERE sh.DispatchId=@Id AND sh.DispatchLineId IN (SELECT DispatchLineId FROM dbo.DispatchLines WHERE DispatchId=@Id ORDER BY DescriptionSnapshot,SourceLineNumber,DispatchLineId OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY) ORDER BY sh.CreatedAt",connection))
            { command.Parameters.AddWithValue("@Id",dispatchId);command.Parameters.AddWithValue("@Skip",(query.LinePage-1)*query.LinePageSize);command.Parameters.AddWithValue("@Take",query.LinePageSize); await using var reader=await command.ExecuteReaderAsync(ct); while(await reader.ReadAsync(ct)) shortages.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),reader.GetString(3),reader.GetString(4),reader.GetDecimal(5),reader.GetString(6),NullableString(reader,7),reader.GetDateTimeOffset(8))); }
        }
        return new(dispatchId,business,number,date,driver,plate,routeId,routeName,notes,status,documents,lines,shortages,created,updated,version,summary,query,documentMatchCount)
          {ExpenseTotal=expenseTotal,PendingExpenseCount=pendingExpenseCount};
    }

    // Both the grid and delivery editor use the same bounded document set.
    // A receipt corrected in Facturas or at cash reconciliation changes the
    // billed tender only after posting. Route payments have their own source.
    internal const string BilledFormsSql = """
        DECLARE @CreditIds nvarchar(max)=(SELECT sale.DocumentId
          FROM #DispatchFormPage page JOIN dbo.SalesDocuments sale ON sale.DocumentId=page.SourceDocumentId
          WHERE sale.BusinessId=@BusinessId AND sale.CreditAmount>0 FOR JSON PATH);
        CREATE TABLE #BillingCreditCollections(DocumentId uniqueidentifier NOT NULL,Amount decimal(19,4),
          FormName nvarchar(160) COLLATE DATABASE_DEFAULT,MethodCode nvarchar(32) COLLATE DATABASE_DEFAULT,FullyPaid bit NOT NULL);
        IF @CreditIds<>N'[]'
        BEGIN
          SELECT credit.DocumentId,credit.WorkSessionId,credit.Amount,credit.FormName,credit.MethodCode
          INTO #DispatchCreditFacts
          FROM accounting.SaleCreditCollectionFacts(@TenantId,@BusinessId,@CreditIds) credit;

          INSERT #BillingCreditCollections(DocumentId,Amount,FormName,MethodCode,FullyPaid)
          SELECT credit.DocumentId,credit.Amount,credit.FormName,credit.MethodCode,
            CONVERT(bit,CASE WHEN SUM(credit.Amount) OVER(PARTITION BY credit.DocumentId)>=sale.CreditAmount THEN 1 ELSE 0 END)
          FROM #DispatchCreditFacts credit
          JOIN dbo.SalesDocuments sale ON sale.DocumentId=credit.DocumentId AND sale.WorkSessionId=credit.WorkSessionId
            AND sale.BusinessId=@BusinessId;
        END;

        CREATE TABLE #BilledForms(DocumentId uniqueidentifier NOT NULL,CashSession bit NOT NULL,
          Uncollected decimal(38,3) NULL,Name nvarchar(160) COLLATE DATABASE_DEFAULT NULL);
        IF EXISTS(SELECT 1 FROM #DispatchFormPage page JOIN dbo.SalesPayments payment ON payment.DocumentId=page.SourceDocumentId)
        BEGIN
          INSERT #BilledForms(DocumentId,CashSession,Uncollected,Name)
          SELECT sale.DocumentId,CONVERT(bit,CASE WHEN sale.CollectionMode=N'Session' THEN 1 ELSE 0 END),
            CASE WHEN sale.CollectionMode=N'Dispatch' THEN effective.Uncollected END,
            COALESCE(NULLIF(effective.EffectiveFormName,N''),NULLIF(payment.PaymentMethodName,N''),
              CASE COALESCE(effective.EffectiveMethodCode,payment.MethodCode)
                WHEN N'Credit' THEN N'Crédito' WHEN N'Cash' THEN N'Efectivo' WHEN N'Transfer' THEN N'Transferencia'
                WHEN N'Deposit' THEN N'Consignación' WHEN N'Card' THEN N'Tarjeta' WHEN N'DebitCard' THEN N'Tarjeta débito'
                WHEN N'CreditCard' THEN N'Tarjeta crédito' ELSE payment.MethodCode END)
          FROM #DispatchFormPage page JOIN dbo.SalesDocuments sale ON sale.DocumentId=page.SourceDocumentId AND sale.BusinessId=@BusinessId
          JOIN dbo.SalesPayments payment ON payment.DocumentId=sale.DocumentId
          OUTER APPLY(SELECT facts.Amount-facts.ReversedUncollectedAmount Uncollected,
              CASE WHEN facts.CollectedOutsideDispatch=1 AND facts.EffectivePaymentRecorded=1 THEN facts.EffectiveFormName END EffectiveFormName,
              CASE WHEN facts.CollectedOutsideDispatch=1 AND facts.EffectivePaymentRecorded=1 THEN facts.EffectiveMethodCode END EffectiveMethodCode
            FROM accounting.SalePaymentPostingFacts(@TenantId,@BusinessId,sale.DocumentId) facts
            WHERE facts.PaymentNumber=payment.PaymentNumber) effective;
        END;

        INSERT #BilledForms(DocumentId,CashSession,Uncollected,Name)
        SELECT DocumentId,1,NULL,COALESCE(NULLIF(FormName,N''),MethodCode) FROM #BillingCreditCollections
        UNION ALL
        SELECT sale.DocumentId,0,NULL,COALESCE(NULLIF(sale.CreditPaymentMethodName,N''),N'Crédito')
        FROM #DispatchFormPage page JOIN dbo.SalesDocuments sale ON sale.DocumentId=page.SourceDocumentId AND sale.BusinessId=@BusinessId
        LEFT JOIN (SELECT DocumentId,SUM(Amount) Amount FROM #BillingCreditCollections GROUP BY DocumentId) paid ON paid.DocumentId=sale.DocumentId
        WHERE sale.CreditAmount>COALESCE(paid.Amount,0);
        CREATE CLUSTERED INDEX IX_BilledForms ON #BilledForms(DocumentId);
        """;

    internal static string[] ReadPaymentForms(SqlDataReader reader,int ordinal) =>
        reader.IsDBNull(ordinal) ? [] :
            System.Text.Json.JsonSerializer.Deserialize<DispatchPaymentFormName[]>(reader.GetString(ordinal))!
                .Select(form=>form.Name).ToArray();

    public async Task<DispatchMutationResult> CreateAsync(DispatchActorIdentity actor, Guid dispatchId, CreateDispatchRequest request, string? vehiclePlate, string? notes, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection=connections.Create(); await connection.OpenAsync(ct); await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(ct);
        try {
          var dispatchNumber=(await numbers.AllocateAsync(connection,transaction,actor.BusinessId,AuralyDocumentTypes.Dispatch,now,ct)).FullNumber;
          await using(var command=new SqlCommand($"""
            DECLARE @ResolvedDriver nvarchar(200),@DriverUserId uniqueidentifier;
            SELECT @ResolvedDriver=party.DisplayName,@DriverUserId=u.UserId
            FROM dbo.Carriers carrier JOIN dbo.Parties party ON party.PartyId=carrier.PartyId AND party.TenantId=carrier.TenantId AND party.IsActive=1
            JOIN dbo.AppUsers u ON u.PartyId=carrier.PartyId AND u.TenantId=carrier.TenantId
            WHERE carrier.CarrierId=@CarrierId AND carrier.TenantId=@TenantId AND carrier.IsActive=1 AND {EligibleDriver};
            IF @DriverUserId IS NULL THROW 51000,N'El transportador debe ser un tercero activo con un usuario vinculado y permiso de ejecutar entregas en esta sede.',1;
            IF LEN(@ResolvedDriver)>160 THROW 51000,N'El nombre del transportador supera los 160 caracteres admitidos por el despacho.',1;
            INSERT dbo.Dispatches(DispatchId,TenantId,BusinessId,DispatchNumber,ScheduledDate,DriverUserId,DriverName,VehiclePlate,RouteId,Notes,Status,PreparedAt,CreatedBy,CreatedAt,UpdatedAt) VALUES(@Id,@TenantId,@BusinessId,@Number,@Date,@DriverUserId,@ResolvedDriver,@Plate,NULL,@Notes,N'Prepared',@Now,@UserId,@Now,@Now);
          """,connection,transaction)) { Scope(command,actor);command.Parameters.AddWithValue("@Id",dispatchId);command.Parameters.AddWithValue("@Number",dispatchNumber);command.Parameters.AddWithValue("@Date",request.ScheduledDate.ToDateTime(TimeOnly.MinValue));command.Parameters.AddWithValue("@CarrierId",(object?)request.DriverCarrierId??DBNull.Value);command.Parameters.AddWithValue("@Plate",(object?)vehiclePlate??DBNull.Value);command.Parameters.AddWithValue("@Notes",(object?)notes??DBNull.Value);command.Parameters.AddWithValue("@Now",now);await command.ExecuteNonQueryAsync(ct); }
          await AttachAsync(connection,transaction,actor,dispatchId,request.SourceDocumentIds,now,ct); await transaction.CommitAsync(ct); return await ResultAsync(actor,dispatchId,ct);
        } catch(SqlException ex) { if(transaction.Connection is {State:ConnectionState.Open})await transaction.RollbackAsync(CancellationToken.None); if(Conflict(ex) is {} conflict)throw conflict;throw; }
    }

    public async Task<DispatchMutationResult> AddDocumentsAsync(DispatchActorIdentity actor, Guid id, IReadOnlyCollection<Guid> documentIds, byte[] rowVersion, DateTimeOffset now, CancellationToken ct)
    {
      await using var connection=connections.Create();await connection.OpenAsync(ct);await using var tx=(SqlTransaction)await connection.BeginTransactionAsync(ct);
      try { await LockPreReleaseAsync(connection,tx,actor,id,rowVersion,ct);await AttachAsync(connection,tx,actor,id,documentIds,now,ct);await TouchAsync(connection,tx,actor,id,now,ct);await tx.CommitAsync(ct);return await ResultAsync(actor,id,ct); } catch(SqlException ex){if(tx.Connection is {State:ConnectionState.Open})await tx.RollbackAsync(CancellationToken.None);if(Conflict(ex) is {} conflict)throw conflict;throw;}
    }

    public async Task<DispatchMutationResult> RemoveDocumentAsync(DispatchActorIdentity actor, Guid id, Guid sourceDocumentId, byte[] rowVersion, DateTimeOffset now, CancellationToken ct)
    {
      await using var connection=connections.Create();await connection.OpenAsync(ct);await using var tx=(SqlTransaction)await connection.BeginTransactionAsync(ct);
      try { await LockPreReleaseAsync(connection,tx,actor,id,rowVersion,ct);await using var command=new SqlCommand("DELETE l FROM dbo.DispatchLines l INNER JOIN dbo.DispatchSourceDocuments d ON d.DispatchSourceDocumentId=l.DispatchSourceDocumentId WHERE d.DispatchId=@Id AND d.SourceDocumentId=@DocumentId; DELETE dbo.DispatchSourceDocuments WHERE DispatchId=@Id AND SourceDocumentId=@DocumentId; IF @@ROWCOUNT<>1 THROW 51000,'El documento no pertenece al despacho.',1;",connection,tx);command.Parameters.AddWithValue("@Id",id);command.Parameters.AddWithValue("@DocumentId",sourceDocumentId);await command.ExecuteNonQueryAsync(ct);await TouchAsync(connection,tx,actor,id,now,ct);await tx.CommitAsync(ct);return await ResultAsync(actor,id,ct);} catch(SqlException ex){if(tx.Connection is {State:ConnectionState.Open})await tx.RollbackAsync(CancellationToken.None);if(Conflict(ex) is {} conflict)throw conflict;throw;}
    }

    public async Task<DispatchMutationResult> TransitionAsync(DispatchActorIdentity actor, Guid id, string target, byte[] rowVersion, string key, DateTimeOffset now, CancellationToken ct)
    {
      await using var connection=connections.Create();await connection.OpenAsync(ct);await using var tx=(SqlTransaction)await connection.BeginTransactionAsync(ct);
      try {
        await using var existing=new SqlCommand("SELECT 1 FROM dbo.DispatchVerificationEvents WHERE BusinessId=@BusinessId AND IdempotencyKey=@Key",connection,tx);existing.Parameters.AddWithValue("@BusinessId",actor.BusinessId);existing.Parameters.AddWithValue("@Key",key);if(await existing.ExecuteScalarAsync(ct) is not null){await tx.RollbackAsync(ct);return await ResultAsync(actor,id,ct);}
        await using var command=new SqlCommand("""
          DECLARE @Current nvarchar(24);SELECT @Current=Status FROM dbo.Dispatches WITH(UPDLOCK,HOLDLOCK) WHERE DispatchId=@Id AND TenantId=@TenantId AND BusinessId=@BusinessId AND RowVersion=@Version;
          IF @Current IS NULL THROW 51000,'El despacho cambió o no existe.',1;
          IF @Target NOT IN(N'Released',N'Cancelled') OR @Current NOT IN(N'Draft',N'Prepared',N'InVerification',N'Verified')
            THROW 51000,N'El despacho ya salió o cambió de estado.',1;
          IF @Target=N'Released' AND NOT EXISTS(SELECT 1 FROM dbo.DispatchSourceDocuments WHERE DispatchId=@Id)
            THROW 51000,N'Agrega documentos antes de liberar el despacho.',1;
          UPDATE dbo.Dispatches SET Status=@Target,
            PreparedAt=CASE WHEN @Target=N'Released' THEN COALESCE(PreparedAt,@Now) ELSE PreparedAt END,
            ReleasedAt=CASE WHEN @Target=N'Released' THEN @Now ELSE ReleasedAt END,
            CancelledAt=CASE WHEN @Target=N'Cancelled' THEN @Now ELSE CancelledAt END,
            UpdatedBy=@UserId,UpdatedAt=@Now WHERE DispatchId=@Id;
          INSERT dbo.DispatchVerificationEvents(DispatchVerificationEventId,BusinessId,DispatchId,QuantityDelta,EventType,UserId,OccurredAt,ReceivedAt,IdempotencyKey)
          VALUES(NEWID(),@BusinessId,@Id,0,N'StatusChanged',@UserId,@Now,@Now,@Key);
        """,connection,tx);Identity(command,actor,id);command.Parameters.Add("@Version",SqlDbType.Timestamp).Value=rowVersion;command.Parameters.AddWithValue("@Target",target);command.Parameters.AddWithValue("@Now",now);command.Parameters.AddWithValue("@Key",key);await command.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);return await ResultAsync(actor,id,ct);
      } catch(SqlException ex){if(tx.Connection is {State:ConnectionState.Open})await tx.RollbackAsync(CancellationToken.None);if(Conflict(ex) is {} conflict)throw conflict;throw;}
    }

    public async Task<DispatchReport> ReportAsync(DispatchActorIdentity actor, Guid id, bool prices, CancellationToken ct)
    {
      await using var connection=connections.Create();await connection.OpenAsync(ct);await using var command=new SqlCommand("""
        SELECT d.DispatchNumber,d.ScheduledDate,d.Status,d.DriverName,d.VehiclePlate,sd.SourceDocumentType,sd.DocumentNumberSnapshot,sd.CustomerNameSnapshot,sd.DeliveryAddressSnapshot,sd.SellerNameSnapshot,l.ProductCodeSnapshot,l.DescriptionSnapshot,l.AssignedQuantity,l.VerifiedQuantity,l.ShortageQuantity,l.UnitPriceSnapshot,l.LineTotalSnapshot,sale.FiscalNumber
        FROM dbo.Dispatches d INNER JOIN dbo.DispatchSourceDocuments sd ON sd.DispatchId=d.DispatchId INNER JOIN dbo.DispatchLines l ON l.DispatchSourceDocumentId=sd.DispatchSourceDocumentId
        JOIN dbo.SalesDocuments sale ON sale.DocumentId=sd.SourceDocumentId AND sale.BusinessId=d.BusinessId
        WHERE d.DispatchId=@Id AND d.TenantId=@TenantId AND d.BusinessId=@BusinessId AND (@ReadAll=1 OR @Settle=1 OR (@ExecuteDeliveries=1 AND d.DriverUserId=@UserId AND d.Status IN(N'Released',N'InDelivery',N'PendingSettlement',N'SettlementProcessing',N'SettlementAttention',N'Closed'))) ORDER BY sd.CustomerNameSnapshot,sd.DocumentNumberSnapshot,l.DescriptionSnapshot
      """,connection);Identity(command,actor,id);var rows=new List<DispatchReportRow>();await using var reader=await command.ExecuteReaderAsync(ct);while(await reader.ReadAsync(ct))rows.Add(new(reader.GetString(0),DateOnly.FromDateTime(reader.GetDateTime(1)),reader.GetString(2),reader.GetString(3),NullableString(reader,4),reader.GetString(5),reader.GetString(6),reader.GetString(7),NullableString(reader,8),reader.GetString(9),reader.GetString(10),reader.GetString(11),reader.GetDecimal(12),reader.GetDecimal(13),reader.GetDecimal(14),prices?reader.GetDecimal(15):null,prices?reader.GetDecimal(16):null){FiscalNumber=NullableString(reader,17)});if(rows.Count==0)throw new DispatchNotFoundException("El despacho no existe o no contiene documentos.");return new($"Manifiesto {rows[0].DispatchNumber}",DateTimeOffset.UtcNow,prices,rows);
    }

    private static async Task AttachAsync(SqlConnection connection,SqlTransaction tx,DispatchActorIdentity actor,Guid id,IReadOnlyCollection<Guid> ids,DateTimeOffset now,CancellationToken ct)
    {
      var table=new DataTable();table.Columns.Add("Id",typeof(Guid));foreach(var value in ids)table.Rows.Add(value);
      await using var command=new SqlCommand($"""
        DECLARE @Locked int;
        -- Lock the same clustered key as return acceptance. A covering business
        -- index would lock a different key and allow both snapshots to win.
        SELECT @Locked=COUNT(*) FROM dbo.SalesDocuments s WITH(UPDLOCK,HOLDLOCK,FORCESEEK(PK_SalesDocuments(DocumentId)))
          JOIN @Ids selected ON selected.Id=s.DocumentId WHERE s.BusinessId=@BusinessId;
        IF (SELECT COUNT(*) FROM dbo.DispatchSourceDocuments WHERE DispatchId=@Id)+(SELECT COUNT(*) FROM @Ids)>@MaxDocuments
          THROW 51000,N'Un despacho admite como máximo 500 documentos.',1;
        IF (SELECT COUNT_BIG(*) FROM dbo.DispatchLines WHERE DispatchId=@Id)
          +(SELECT COUNT_BIG(*) FROM dbo.SalesDocumentLines line JOIN @Ids selected ON selected.Id=line.DocumentId
            WHERE line.Quantity>COALESCE((SELECT SUM(returned.Quantity) FROM dbo.SalesReturnLines returned
              WHERE returned.OriginalDocumentId=line.DocumentId AND returned.OriginalLineNumber=line.LineNumber),0))>@MaxLines
          THROW 51000,N'Un despacho admite como máximo 10.000 líneas de productos. Divide las ventas en varios despachos.',1;
        IF EXISTS(SELECT 1 FROM @Ids i WHERE NOT EXISTS(SELECT 1 FROM dbo.SalesDocuments s WHERE s.DocumentId=i.Id AND s.BusinessId=@BusinessId AND s.ProcessingStatus=N'Completed' AND s.DocumentType IN(N'SalesInvoice',N'SalesReceipt'))) THROW 51000,'Uno o más documentos no son ventas procesadas de la sede.',1;
        IF EXISTS(SELECT 1 FROM @Ids i INNER JOIN dbo.DispatchSourceDocuments sd ON sd.SourceDocumentId=i.Id INNER JOIN dbo.Dispatches d ON d.DispatchId=sd.DispatchId WHERE d.Status<>N'Cancelled') THROW 51000,'Una venta ya pertenece a otro despacho activo.',1;
        IF EXISTS(SELECT 1 FROM @Ids i JOIN dbo.SalesDocuments s ON s.DocumentId=i.Id
          {SaleReturnBalanceSql}
          WHERE remaining.Total<=0 OR NOT EXISTS(SELECT 1 FROM dbo.SalesDocumentLines line
            WHERE line.DocumentId=s.DocumentId AND line.Quantity>COALESCE((SELECT SUM(returned.Quantity)
              FROM dbo.SalesReturnLines returned WHERE returned.OriginalDocumentId=line.DocumentId
                AND returned.OriginalLineNumber=line.LineNumber),0)))
          THROW 51000,N'Una venta ya no tiene mercancía pendiente después de sus devoluciones.',1;
        INSERT dbo.DispatchSourceDocuments(DispatchSourceDocumentId,DispatchId,SourceDocumentId,SourceDocumentType,DocumentNumberSnapshot,CustomerId,CustomerNameSnapshot,DeliveryAddressSnapshot,DeliveryPhoneSnapshot,SellerId,SellerNameSnapshot,DocumentTotalSnapshot,CreditAmountSnapshot,Status,CreatedAt)
        SELECT NEWID(),@Id,s.DocumentId,s.DocumentType,s.DocumentNumber,s.CustomerId,
          COALESCE(delivery.CustomerNameSnapshot,NULLIF(p.DisplayName,N''),NULLIF(p.LegalName,N''),CASE WHEN s.CustomerId IS NULL THEN N'Consumidor final' END,s.CustomerIdentification),
          COALESCE(delivery.DeliveryAddressSnapshot,site.AddressLine),delivery.CustomerPhoneSnapshot,
          s.SoldByUserId,COALESCE(NULLIF(CONCAT(u.FirstName,N' ',u.LastName),N' '),N'Sin vendedor'),remaining.Total,remaining.Credit,N'Pending',@Now
        FROM @Ids i INNER JOIN dbo.SalesDocuments s ON s.DocumentId=i.Id
        {RestaurantDeliverySql}
        LEFT JOIN dbo.Customers c ON c.CustomerId=s.CustomerId LEFT JOIN dbo.Parties p ON p.PartyId=c.PartyId LEFT JOIN dbo.AppUsers u ON u.UserId=s.SoldByUserId
        OUTER APPLY(SELECT TOP(1) ps.AddressLine FROM dbo.PartySites ps WHERE ps.PartyId=p.PartyId AND ps.IsActive=1 ORDER BY ps.IsPrimary DESC,ps.CreatedAt,ps.PartySiteId) site
        {SaleReturnBalanceSql};
        INSERT dbo.DispatchLines(DispatchLineId,DispatchId,DispatchSourceDocumentId,SourceLineNumber,ProductId,ProductCodeSnapshot,DescriptionSnapshot,AssignedQuantity,VerifiedQuantity,ShortageQuantity,UnitPriceSnapshot,LineTotalSnapshot,Status)
        SELECT NEWID(),@Id,sd.DispatchSourceDocumentId,l.LineNumber,l.ProductId,COALESCE(p.ProductCode,p.Sku,CONVERT(nvarchar(36),p.ProductId)),l.Description,l.Quantity-COALESCE(returned.Quantity,0),0,0,l.UnitPrice,l.LineTotal-COALESCE(returned.Total,0),N'Pending'
        FROM @Ids i INNER JOIN dbo.DispatchSourceDocuments sd ON sd.DispatchId=@Id AND sd.SourceDocumentId=i.Id INNER JOIN dbo.SalesDocumentLines l ON l.DocumentId=i.Id INNER JOIN dbo.Products p ON p.ProductId=l.ProductId
        OUTER APPLY(SELECT SUM(prior.Quantity) Quantity,SUM(prior.LineTotal) Total FROM dbo.SalesReturnLines prior
          WHERE prior.OriginalDocumentId=l.DocumentId AND prior.OriginalLineNumber=l.LineNumber) returned
        WHERE l.Quantity>COALESCE(returned.Quantity,0);
      """,connection,tx);command.Parameters.AddWithValue("@MaxDocuments",DispatchLimits.MaximumDocuments);command.Parameters.AddWithValue("@MaxLines",DispatchLimits.MaximumProductLines);var parameter=command.Parameters.AddWithValue("@Ids",table);parameter.SqlDbType=SqlDbType.Structured;parameter.TypeName="dbo.GuidIdList";command.Parameters.AddWithValue("@Id",id);command.Parameters.AddWithValue("@BusinessId",actor.BusinessId);command.Parameters.AddWithValue("@Now",now);await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task LockPreReleaseAsync(SqlConnection c,SqlTransaction tx,DispatchActorIdentity actor,Guid id,byte[] version,CancellationToken ct){await using var command=new SqlCommand("SELECT 1 FROM dbo.Dispatches WITH(UPDLOCK,HOLDLOCK) WHERE DispatchId=@Id AND TenantId=@TenantId AND BusinessId=@BusinessId AND Status IN(N'Draft',N'Prepared') AND RowVersion=@Version",c,tx);Identity(command,actor,id);command.Parameters.Add("@Version",SqlDbType.Timestamp).Value=version;var value=await command.ExecuteScalarAsync(ct);if(value is not int)throw new DispatchConflictException("El despacho cambió o ya no se puede editar.");}
    private static async Task TouchAsync(SqlConnection c,SqlTransaction tx,DispatchActorIdentity actor,Guid id,DateTimeOffset now,CancellationToken ct){await using var command=new SqlCommand("UPDATE dbo.Dispatches SET UpdatedBy=@UserId,UpdatedAt=@Now WHERE DispatchId=@Id",c,tx);command.Parameters.AddWithValue("@Id",id);command.Parameters.AddWithValue("@UserId",actor.UserId);command.Parameters.AddWithValue("@Now",now);await command.ExecuteNonQueryAsync(ct);}
    private async Task<DispatchMutationResult> ResultAsync(DispatchActorIdentity actor, Guid id, CancellationToken ct)
    {
        await using var connection=connections.Create(); await connection.OpenAsync(ct);
        await using var command=new SqlCommand("""
            SELECT d.DispatchNumber,d.Status,COUNT(DISTINCT sd.DispatchSourceDocumentId),COUNT(l.DispatchLineId),
              COALESCE(SUM(l.AssignedQuantity),0),COALESCE(SUM(l.VerifiedQuantity),0),COALESCE(SUM(l.ShortageQuantity),0),d.RowVersion,
              COUNT(CASE WHEN l.AssignedQuantity<>l.VerifiedQuantity+l.ShortageQuantity THEN 1 END)
            FROM dbo.Dispatches d
            LEFT JOIN dbo.DispatchSourceDocuments sd ON sd.DispatchId=d.DispatchId
            LEFT JOIN dbo.DispatchLines l ON l.DispatchSourceDocumentId=sd.DispatchSourceDocumentId
            WHERE d.DispatchId=@Id AND d.TenantId=@TenantId AND d.BusinessId=@BusinessId
            GROUP BY d.DispatchNumber,d.Status,d.RowVersion;
            """,connection);
        Identity(command,actor,id);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if(!await reader.ReadAsync(ct))throw new DispatchNotFoundException("El despacho no existe.");
        return new DispatchMutationResult(id,reader.GetString(0),reader.GetString(1),reader.GetInt32(2),reader.GetInt32(3),
            reader.GetDecimal(4),reader.GetDecimal(5),reader.GetDecimal(6),Version(reader,7),PendingLineCount:reader.GetInt32(8));
    }
    private static void AddQuery(SqlCommand c,DispatchActorIdentity a,DispatchQuery q){Scope(c,a);c.Parameters.AddWithValue("@Mine",q.Mine);c.Parameters.AddWithValue("@Search",(object?)q.Search??DBNull.Value);c.Parameters.AddWithValue("@Status",(object?)q.Status??DBNull.Value);c.Parameters.AddWithValue("@From",q.From.HasValue?q.From.Value.ToDateTime(TimeOnly.MinValue):DBNull.Value);c.Parameters.AddWithValue("@To",q.To.HasValue?q.To.Value.ToDateTime(TimeOnly.MinValue):DBNull.Value);}
    private static void Scope(SqlCommand c,DispatchActorIdentity a){c.Parameters.AddWithValue("@TenantId",a.TenantId);c.Parameters.AddWithValue("@BusinessId",a.BusinessId);c.Parameters.AddWithValue("@UserId",a.UserId);c.Parameters.AddWithValue("@ExecuteDeliveries",a.Permissions.Contains(DispatchPermissionCodes.ExecuteDeliveries));c.Parameters.AddWithValue("@ReadAll",a.Permissions.Contains(DispatchPermissionCodes.ReadAll));c.Parameters.AddWithValue("@Settle",a.Permissions.Contains(DispatchPermissionCodes.Settle));}
    private static void Identity(SqlCommand c,DispatchActorIdentity a,Guid id){Scope(c,a);c.Parameters.AddWithValue("@Id",id);}
    private static string Version(SqlDataReader r,int i)=>Convert.ToBase64String((byte[])r.GetValue(i));
    private static string? NullableString(SqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetString(i);
    private static Guid? NullableGuid(SqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetGuid(i);
    private static DispatchConflictException? Conflict(SqlException ex)=>ex.Number switch {
        51000=>new DispatchConflictException(ex.Message),
        2601 or 2627=>new DispatchConflictException("Otro usuario modificó los documentos del despacho. Actualiza antes de continuar."),
        _=>null
    };
}
