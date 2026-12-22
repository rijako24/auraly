using Auraly.Application.Returns;
using Auraly.Contracts.Returns;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed class SqlSalesReturnQueryStore(SqlServerConnectionFactory connections)
    : ISalesReturnQueryStore
{
    public async Task<ReturnableSalePage> ListReturnableSalesAsync(
        SalesReturnUserIdentity user, ReturnableSalesQuery query,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH Returned AS
            (
              SELECT l.OriginalDocumentId,l.OriginalLineNumber,
                     SUM(l.Quantity) ReturnedQuantity,SUM(l.LineTotal) ReturnedTotal
              FROM dbo.SalesReturnLines l
              INNER JOIN dbo.SalesReturns r ON r.ReturnId=l.ReturnId
              WHERE r.BusinessId=@BusinessId
              GROUP BY l.OriginalDocumentId,l.OriginalLineNumber
            ), Sales AS
            (
              SELECT d.DocumentId,d.DocumentNumber,
                     COALESCE(d.FiscalNumber,N'') FiscalNumber,
                     COALESCE(d.CufeReceived,N'') CufeReceived,d.IssuedAt,
                     d.CustomerId,COALESCE(NULLIF(p.DisplayName,N''),NULLIF(p.LegalName,N''),
                       NULLIF(d.CustomerIdentification,N''),N'Consumidor final') CustomerName,
                     d.CustomerIdentification,d.WarehouseId,w.Name WarehouseName,d.PayableAmount,
                     COALESCE(SUM(x.ReturnedTotal),0) ReturnedTotal,
                     CAST(CASE WHEN SUM(CASE WHEN l.Quantity>COALESCE(x.ReturnedQuantity,0)
                                              THEN 1 ELSE 0 END)>0 THEN 1 ELSE 0 END AS BIT) HasAvailable,
                     COALESCE(d.FiscalStatus,N'No aplica') FiscalStatus
              FROM dbo.SalesDocuments d
              INNER JOIN dbo.Businesses b ON b.BusinessId=d.BusinessId AND b.TenantId=@TenantId
              INNER JOIN dbo.Warehouses w ON w.WarehouseId=d.WarehouseId
              INNER JOIN dbo.SalesDocumentLines l ON l.DocumentId=d.DocumentId
              LEFT JOIN Returned x ON x.OriginalDocumentId=l.DocumentId
                                  AND x.OriginalLineNumber=l.LineNumber
              LEFT JOIN dbo.Customers c ON c.CustomerId=d.CustomerId
              LEFT JOIN dbo.Parties p ON p.PartyId=c.PartyId
              WHERE d.BusinessId=@BusinessId
                AND d.DocumentType IN(N'SalesInvoice',N'SalesReceipt')
                AND d.ProcessingStatus=N'Completed'
                AND (@From IS NULL OR d.IssuedAt>=@From)
                AND (@To IS NULL OR d.IssuedAt<DATEADD(DAY,1,@To))
                AND (@Search IS NULL OR d.DocumentNumber LIKE N'%'+@Search+N'%'
                  OR d.FiscalNumber LIKE N'%'+@Search+N'%'
                  OR d.CufeReceived LIKE N'%'+@Search+N'%'
                  OR d.CustomerIdentification LIKE N'%'+@Search+N'%'
                  OR p.DisplayName LIKE N'%'+@Search+N'%'
                  OR p.LegalName LIKE N'%'+@Search+N'%'
                  OR EXISTS(SELECT 1 FROM dbo.SalesDocumentLines matchedLine
                    INNER JOIN dbo.Products product ON product.ProductId=matchedLine.ProductId
                    WHERE matchedLine.DocumentId=d.DocumentId AND
                      (product.ProductCode LIKE N'%'+@Search+N'%' OR
                       product.Reference LIKE N'%'+@Search+N'%' OR
                       product.Name LIKE N'%'+@Search+N'%')))
                AND (@CustomerId IS NULL OR d.CustomerId=@CustomerId)
                AND (@Customer IS NULL OR d.CustomerIdentification LIKE N'%'+@Customer+N'%'
                  OR p.DisplayName LIKE N'%'+@Customer+N'%'
                  OR p.LegalName LIKE N'%'+@Customer+N'%')
              GROUP BY d.DocumentId,d.DocumentNumber,d.FiscalNumber,d.CufeReceived,d.IssuedAt,
                       d.CustomerId,p.DisplayName,p.LegalName,d.CustomerIdentification,
                       d.WarehouseId,w.Name,d.PayableAmount,d.FiscalStatus
            )
            SELECT DocumentId,DocumentNumber,FiscalNumber,CufeReceived,IssuedAt,CustomerId,
                   CustomerName,CustomerIdentification,WarehouseId,WarehouseName,PayableAmount,
                   ReturnedTotal,HasAvailable,FiscalStatus
            INTO #MatchedSales FROM Sales
            WHERE @Available IS NULL OR HasAvailable=@Available;
            SELECT * FROM #MatchedSales
            ORDER BY IssuedAt DESC,DocumentId
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            SELECT COUNT(*) FROM #MatchedSales;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        Scope(command, user);
        command.Parameters.AddWithValue("@Search", (object?)query.Search ?? DBNull.Value);
        command.Parameters.AddWithValue("@CustomerId", (object?)query.CustomerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@Customer", (object?)query.Customer ?? DBNull.Value);
        command.Parameters.AddWithValue("@From", (object?)query.From?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value);
        command.Parameters.AddWithValue("@To", (object?)query.To?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value);
        command.Parameters.AddWithValue("@Available", (object?)query.WithAvailableQuantity ?? DBNull.Value);
        command.Parameters.AddWithValue("@Offset", (query.Page - 1) * query.PageSize);
        command.Parameters.AddWithValue("@PageSize", query.PageSize);
        var items = new List<ReturnableSaleListItem>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new ReturnableSaleListItem(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetDateTimeOffset(4), reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.GetString(6), reader.GetString(7), reader.GetGuid(8), reader.GetString(9),
                reader.GetDecimal(10), reader.GetDecimal(11), reader.GetBoolean(12), reader.GetString(13)));
        }
        await reader.NextResultAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken)) total = reader.GetInt32(0);
        return new ReturnableSalePage(items, query.Page, query.PageSize, total);
    }

    public async Task<ReturnableSale?> GetReturnableSaleAsync(
        SalesReturnUserIdentity user, Guid documentId, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        const string headerSql = """
            SELECT d.DocumentNumber,COALESCE(d.FiscalNumber,N''),COALESCE(d.CufeReceived,N''),d.IssuedAt,d.CustomerId,
                   COALESCE(NULLIF(p.DisplayName,N''),NULLIF(p.LegalName,N''),
                     NULLIF(d.CustomerIdentification,N''),N'Consumidor final'),
                   d.CustomerIdentification,d.WarehouseId,w.Name,d.PayableAmount,
                   COALESCE(prior.Total,0),
                   COALESCE((SELECT SUM(r.OutstandingAmount) FROM dbo.Receivables r
                             WHERE r.SourceDocumentId=d.DocumentId
                               AND r.SourceDocumentType=d.DocumentType
                               AND r.Status IN(N'Open',N'PartiallyPaid')),0),
                   COALESCE(d.FiscalStatus,N'No aplica'),
                   d.UntaxedAmount+d.TaxAmount,
                   d.PayableAmount-d.UntaxedAmount-d.TaxAmount,
                   d.UntaxedAmount+d.TaxAmount-COALESCE(prior.Unrounded,0),
                   d.PayableAmount-d.UntaxedAmount-d.TaxAmount-
                     COALESCE(prior.Rounding,0),
                   CAST(CASE WHEN d.TableId IS NOT NULL AND EXISTS(
                     SELECT 1 FROM sales.RestaurantCheckoutLines restaurant
                     WHERE restaurant.DocumentId=d.DocumentId)
                     THEN 1 ELSE 0 END AS bit),COALESCE(refund.AvailableAmount,0),
                   CONVERT(bit,CASE WHEN originalTax.WithholdingTotal>0 THEN 1 ELSE 0 END),
                   CASE WHEN center.CostCenterId IS NOT NULL THEN CONCAT(center.Code,N' · ',center.Name) END,
                   activeCenter.CostCenterId
            FROM dbo.SalesDocuments d
            OUTER APPLY accounting.SaleRefundAvailability(@TenantId,@BusinessId,d.DocumentId) refund
            OUTER APPLY accounting.ReturnSourceCostCenter(@TenantId,@BusinessId,d.DocumentId,d.DocumentType) center
            LEFT JOIN dbo.AccountingCostCenters activeCenter ON activeCenter.TenantId=@TenantId
              AND activeCenter.CostCenterId=center.CostCenterId AND activeCenter.IsActive=1
            LEFT JOIN dbo.DocumentWithholdingSnapshots originalTax ON originalTax.DocumentId=d.DocumentId
              AND originalTax.DocumentType=d.DocumentType AND originalTax.BusinessId=d.BusinessId
            OUTER APPLY (
              SELECT SUM(r.TotalAmount) Total,
                     SUM(r.UntaxedAmount+r.TaxAmount) Unrounded,
                     SUM(r.TotalAmount-r.UntaxedAmount-r.TaxAmount) Rounding
              FROM dbo.SalesReturns r WHERE r.OriginalDocumentId=d.DocumentId
            ) prior
            INNER JOIN dbo.Businesses b ON b.BusinessId=d.BusinessId AND b.TenantId=@TenantId
            INNER JOIN dbo.Warehouses w ON w.WarehouseId=d.WarehouseId
            LEFT JOIN dbo.Customers c ON c.CustomerId=d.CustomerId
            LEFT JOIN dbo.Parties p ON p.PartyId=c.PartyId
            WHERE d.DocumentId=@Id AND d.BusinessId=@BusinessId
              AND d.DocumentType IN(N'SalesInvoice',N'SalesReceipt')
              AND d.ProcessingStatus=N'Completed';
            """;
        string number; string fiscal; string cufe; DateTimeOffset issued; Guid? customerId;
        string customerName; string identification; Guid warehouseId; string warehouseName;
        decimal total; decimal returned; decimal receivable; string fiscalStatus;
        decimal originalUnrounded; decimal originalRounding;
        decimal unroundedOutstanding; decimal remainingRounding;
        bool isRestaurant; decimal refundAvailable; bool hasWithholdings; string? costCenterLabel; Guid? activeCostCenterId;
        await using (var command = new SqlCommand(headerSql, connection))
        {
            Scope(command, user); command.Parameters.AddWithValue("@Id", documentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            number=reader.GetString(0); fiscal=reader.GetString(1); cufe=reader.GetString(2);
            issued=reader.GetDateTimeOffset(3); customerId=reader.IsDBNull(4)?null:reader.GetGuid(4);
            customerName=reader.GetString(5); identification=reader.GetString(6);
            warehouseId=reader.GetGuid(7); warehouseName=reader.GetString(8);
            total=reader.GetDecimal(9); returned=reader.GetDecimal(10);
            receivable=reader.GetDecimal(11); fiscalStatus=reader.GetString(12);
            originalUnrounded=reader.GetDecimal(13); originalRounding=reader.GetDecimal(14);
            unroundedOutstanding=reader.GetDecimal(15); remainingRounding=reader.GetDecimal(16);
            isRestaurant=reader.GetBoolean(17);
            refundAvailable=reader.GetDecimal(18); hasWithholdings=reader.GetBoolean(19);
            costCenterLabel=reader.IsDBNull(20)?null:reader.GetString(20);
            activeCostCenterId=reader.IsDBNull(21)?null:reader.GetGuid(21);
        }
        var payments = await LoadPaymentsAsync(connection, user, documentId, cancellationToken);
        var lines = await LoadLinesAsync(connection, documentId, cancellationToken);
        var charges = await LoadChargesAsync(connection, documentId, cancellationToken);
        return new ReturnableSale(documentId, number, fiscal, cufe, issued, customerId,
            customerName, identification, warehouseId, warehouseName, total, returned,
            receivable, fiscalStatus, payments, lines, charges,
            originalUnrounded, originalRounding, unroundedOutstanding,
            remainingRounding, isRestaurant, refundAvailable, hasWithholdings, costCenterLabel, activeCostCenterId);
    }

    public async Task<SalesReturnPage> ListReturnsAsync(
        SalesReturnUserIdentity user, SalesReturnQuery query, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT r.ReturnId,r.ReturnedAt
            INTO #MatchedReturns FROM dbo.SalesReturns r
            INNER JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId AND b.TenantId=@TenantId
            INNER JOIN dbo.SalesDocuments d ON d.DocumentId=r.OriginalDocumentId
            LEFT JOIN dbo.Customers c ON c.CustomerId=r.CustomerId
            LEFT JOIN dbo.Parties p ON p.PartyId=c.PartyId
            WHERE r.BusinessId=@BusinessId
              AND (@CustomerId IS NULL OR r.CustomerId=@CustomerId)
              AND (@OriginalDocumentId IS NULL OR r.OriginalDocumentId=@OriginalDocumentId)
              AND (@Status IS NULL OR r.Status=@Status)
              AND (@From IS NULL OR r.ReturnedAt>=@From)
              AND (@To IS NULL OR r.ReturnedAt<DATEADD(DAY,1,@To))
              AND (@Search IS NULL OR r.DocumentNumber LIKE N'%'+@Search+N'%'
                OR d.DocumentNumber LIKE N'%'+@Search+N'%'
                OR r.CustomerIdentification LIKE N'%'+@Search+N'%'
                OR p.DisplayName LIKE N'%'+@Search+N'%' OR p.LegalName LIKE N'%'+@Search+N'%');
            WITH Page AS
            (
                SELECT ReturnId,ReturnedAt FROM #MatchedReturns
                ORDER BY ReturnedAt DESC,ReturnId
                OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY
            )
            SELECT r.ReturnId,r.DocumentNumber,r.OriginalDocumentId,d.DocumentNumber OriginalDocumentNumber,
                   COALESCE(NULLIF(p.DisplayName,N''),NULLIF(p.LegalName,N''),
                     NULLIF(r.CustomerIdentification,N''),N'Consumidor final') CustomerName,
                   r.ReturnedAt,r.EconomicResolution,r.TotalAmount,r.Status,r.FiscalStatus,
                   r.ReasonCode,d.FiscalNumber OriginalFiscalNumber,r.CorrectionCode
            FROM Page page
            JOIN dbo.SalesReturns r ON r.ReturnId=page.ReturnId
            JOIN dbo.SalesDocuments d ON d.DocumentId=r.OriginalDocumentId
            LEFT JOIN dbo.Customers c ON c.CustomerId=r.CustomerId
            LEFT JOIN dbo.Parties p ON p.PartyId=c.PartyId
            ORDER BY page.ReturnedAt DESC,page.ReturnId;
            SELECT COUNT(*) FROM #MatchedReturns;
            """;
        await using var connection=connections.Create(); await connection.OpenAsync(cancellationToken);
        await using var command=new SqlCommand(sql,connection); Scope(command,user);
        command.Parameters.AddWithValue("@Search",(object?)query.Search??DBNull.Value);
        command.Parameters.AddWithValue("@CustomerId",(object?)query.CustomerId??DBNull.Value);
        command.Parameters.AddWithValue("@OriginalDocumentId",(object?)query.OriginalDocumentId??DBNull.Value);
        command.Parameters.AddWithValue("@Status",(object?)query.Status??DBNull.Value);
        command.Parameters.AddWithValue("@From",(object?)query.From?.ToDateTime(TimeOnly.MinValue)??DBNull.Value);
        command.Parameters.AddWithValue("@To",(object?)query.To?.ToDateTime(TimeOnly.MinValue)??DBNull.Value);
        command.Parameters.AddWithValue("@Offset",(query.Page-1)*query.PageSize);
        command.Parameters.AddWithValue("@PageSize",query.PageSize);
        var items=new List<SalesReturnListItem>();var total=0;
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        while(await reader.ReadAsync(cancellationToken))
        {
            items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetGuid(2),reader.GetString(3),
                reader.GetString(4),reader.GetDateTimeOffset(5),reader.GetString(6),reader.GetDecimal(7),
                reader.GetString(8),reader.IsDBNull(9)?null:reader.GetString(9),reader.GetString(10),
                reader.IsDBNull(11)?null:reader.GetString(11),reader.GetString(12)));
        }
        await reader.NextResultAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken)) total=reader.GetInt32(0);
        return new(items,query.Page,query.PageSize,total);
    }

    public async Task<SalesReturnDetail?> GetReturnAsync(
        SalesReturnUserIdentity user, Guid returnId, CancellationToken cancellationToken)
    {
        await using var connection=connections.Create();await connection.OpenAsync(cancellationToken);
        const string headerSql="""
            SELECT r.DocumentNumber,r.OriginalDocumentId,d.DocumentNumber,
                   COALESCE(NULLIF(JSON_VALUE(originalPayload.PayloadJson,'$.commercialSnapshot.customerName'),N''),
                     NULLIF(r.CustomerIdentification,N''),N'Consumidor final'),
                   r.CustomerIdentification,r.WarehouseId,w.Name,r.ReturnedAt,r.EconomicResolution,
                   r.RefundMethodCode,r.UntaxedAmount,r.TaxAmount,r.TotalAmount,r.Status,r.FiscalStatus,
                   r.ReasonCode,r.ReasonDescription,r.Notes,b.Name,t.Name,
                   COALESCE(CONVERT(int,JSON_VALUE(returnPayload.PayloadJson,'$.printTemplateVersion')),1),d.FiscalNumber,
                   r.CorrectionCode,r.ReceivableReversalAmount,COALESCE(withholding.NetAmount,r.TotalAmount)
            FROM dbo.SalesReturns r
            INNER JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId AND b.TenantId=@TenantId
            INNER JOIN dbo.Tenants t ON t.TenantId=b.TenantId
            INNER JOIN dbo.SalesDocuments d ON d.DocumentId=r.OriginalDocumentId
            INNER JOIN dbo.Warehouses w ON w.WarehouseId=r.WarehouseId
            LEFT JOIN dbo.DocumentProcessingPayloads originalPayload
              ON originalPayload.DocumentId=d.DocumentId AND originalPayload.BusinessId=d.BusinessId
            LEFT JOIN dbo.DocumentProcessingPayloads returnPayload
              ON returnPayload.DocumentId=r.ReturnId AND returnPayload.BusinessId=r.BusinessId
            LEFT JOIN dbo.DocumentWithholdingSnapshots withholding ON withholding.DocumentId=r.ReturnId
              AND withholding.DocumentType=N'SalesReturn' AND withholding.BusinessId=r.BusinessId
            WHERE r.ReturnId=@Id AND r.BusinessId=@BusinessId;
            """;
        string? originalFiscalNumber;string number;Guid originalId;string originalNumber;string customer;string identification;
        Guid warehouseId;string warehouse;DateTimeOffset returnedAt;string resolution;string? method;
        decimal untaxed;decimal tax;decimal total;string status;string? fiscalStatus;string reason;
        string description;string? notes;string businessName;string companyName;int templateVersion;
        string correctionCode; decimal? receivableReversalAmount; decimal netSettlementAmount;
        await using(var command=new SqlCommand(headerSql,connection))
        {
            Scope(command,user);command.Parameters.AddWithValue("@Id",returnId);
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            if(!await reader.ReadAsync(cancellationToken))return null;
            number=reader.GetString(0);originalId=reader.GetGuid(1);originalNumber=reader.GetString(2);
            customer=reader.GetString(3);identification=reader.GetString(4);warehouseId=reader.GetGuid(5);
            warehouse=reader.GetString(6);returnedAt=reader.GetDateTimeOffset(7);resolution=reader.GetString(8);
            method=reader.IsDBNull(9)?null:reader.GetString(9);untaxed=reader.GetDecimal(10);
            tax=reader.GetDecimal(11);total=reader.GetDecimal(12);status=reader.GetString(13);
            fiscalStatus=reader.IsDBNull(14)?null:reader.GetString(14);reason=reader.GetString(15);
            description=reader.GetString(16);notes=reader.IsDBNull(17)?null:reader.GetString(17);businessName=reader.GetString(18);companyName=reader.GetString(19);templateVersion=reader.GetInt32(20);originalFiscalNumber=reader.IsDBNull(21)?null:reader.GetString(21);
            correctionCode=reader.GetString(22);
            receivableReversalAmount=reader.IsDBNull(23)?null:reader.GetDecimal(23);
            netSettlementAmount=reader.GetDecimal(24);
        }
        var lines=new List<SalesReturnLineSnapshot>();
        var charges=new List<SalesReturnChargeSnapshot>();
        await using(var command=new SqlCommand("""
            SELECT LineNumber,OriginalLineNumber,ProductId,DescriptionSnapshot,Quantity,UnitPrice,
                   DiscountAmount,TaxCode,TaxRate,UntaxedAmount,TaxAmount,LineTotal,
                   RecognizedUnitCost,InventoryDisposition
            FROM dbo.SalesReturnLines WHERE ReturnId=@Id ORDER BY LineNumber;
            SELECT AppliedChargeId,ChargeId,Code,Name,Amount,InvoicedAmount,ExpenseAmount,
                   InvoicedUntaxedAmount,InvoicedTaxAmount,TaxCode,TaxRate,
                   SupplierUntaxedAmount,SupplierVatAmount,SupplierId,ExpenseAccountId,CostCenterId
            FROM dbo.SalesReturnCharges WHERE ReturnId=@Id ORDER BY Code,AppliedChargeId;
            """,connection))
        {
            command.Parameters.AddWithValue("@Id",returnId);
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))lines.Add(new(reader.GetInt32(0),reader.GetInt32(1),
                reader.GetGuid(2),reader.GetString(3),reader.GetDecimal(4),reader.GetDecimal(5),
                reader.GetDecimal(6),reader.GetString(7),reader.GetDecimal(8),reader.GetDecimal(9),
                reader.GetDecimal(10),reader.GetDecimal(11),reader.GetDecimal(12),reader.GetString(13)));
            await reader.NextResultAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken)) charges.Add(new(
                reader.GetGuid(0),reader.GetGuid(1),reader.GetString(2),reader.GetString(3),
                reader.GetDecimal(4),reader.GetDecimal(5),reader.GetDecimal(6),reader.GetDecimal(7),
                reader.GetDecimal(8),reader.GetString(9),reader.GetDecimal(10),reader.GetDecimal(11),
                reader.GetDecimal(12),reader.GetGuid(13),reader.GetGuid(14),reader.IsDBNull(15)?null:reader.GetGuid(15)));
        }
        return new(returnId,number,originalId,originalNumber,customer,identification,warehouseId,
            warehouse,returnedAt,resolution,method,untaxed,tax,total,status,fiscalStatus,reason,
            description,notes,lines,charges,businessName,companyName,PrintTemplateVersion:templateVersion)
            {
                OriginalFiscalNumber = originalFiscalNumber,
                CorrectionCode = correctionCode,
                ReceivableReversalAmount = receivableReversalAmount,
                NetSettlementAmount = netSettlementAmount
            };
    }

    private static async Task<IReadOnlyList<ReturnableSalePayment>> LoadPaymentsAsync(
        SqlConnection connection,SalesReturnUserIdentity user,Guid documentId,CancellationToken cancellationToken)
    {
        await using var command=new SqlCommand("""
            SELECT p.PaymentNumber,p.EffectiveMethodCode,p.EffectiveAmount,COALESCE(prior.Amount,0),
                   p.EffectiveCardFranchiseCode,p.EffectiveApprovalNumber,CONVERT(uniqueidentifier,NULL) DispatchPaymentId
            FROM dbo.SalesDocuments sale
            CROSS APPLY accounting.SalePaymentPostingFacts(@TenantId,@BusinessId,sale.DocumentId) p
            OUTER APPLY(SELECT SUM(COALESCE(withholding.NetAmount,returned.TotalAmount)-COALESCE(returned.ReceivableReversalAmount,0)) Amount FROM dbo.SalesReturns returned
              LEFT JOIN dbo.DocumentWithholdingSnapshots withholding ON withholding.DocumentId=returned.ReturnId
                AND withholding.DocumentType=N'SalesReturn' AND withholding.BusinessId=returned.BusinessId
              WHERE returned.OriginalDocumentId=p.DocumentId AND returned.OriginalPaymentNumber=p.PaymentNumber
                AND returned.EconomicResolution=N'Refund') prior
            WHERE sale.DocumentId=@Id AND p.CollectedOutsideDispatch=1 AND p.EffectivePaymentReady=1
            UNION ALL
            SELECT CONVERT(int,ROW_NUMBER() OVER(ORDER BY payment.PaymentId)),payment.MethodCode,payment.Amount,
              COALESCE(prior.Amount,0),payment.CardFranchiseCode,payment.ApprovalNumber,payment.PaymentId
            FROM dbo.SalesDocuments sale JOIN dbo.DispatchSourceDocuments source ON source.SourceDocumentId=sale.DocumentId
            JOIN dispatch.Closures closure ON closure.DispatchId=source.DispatchId AND closure.BusinessId=sale.BusinessId
            JOIN dbo.AccountingPostingJobs posted ON posted.SourceDocumentId=closure.DispatchSettlementId
              AND posted.SourceDocumentType=N'DispatchCashDifference' AND posted.BusinessId=sale.BusinessId
              AND posted.Status IN(N'Posted',N'CommercialEffectsApplied')
            CROSS APPLY dispatch.EffectivePayments(source.DispatchId) payment
            OUTER APPLY(SELECT SUM(COALESCE(withholding.NetAmount,returned.TotalAmount)-COALESCE(returned.ReceivableReversalAmount,0)) Amount FROM dbo.SalesReturns returned
              LEFT JOIN dbo.DocumentWithholdingSnapshots withholding ON withholding.DocumentId=returned.ReturnId
                AND withholding.DocumentType=N'SalesReturn' AND withholding.BusinessId=returned.BusinessId
              WHERE returned.OriginalDispatchPaymentId=payment.PaymentId AND returned.EconomicResolution=N'Refund') prior
            WHERE sale.DocumentId=@Id AND sale.CollectionMode=N'Dispatch'
              AND payment.DispatchSourceDocumentId=source.DispatchSourceDocumentId AND payment.ApplicationType=N'InvoicePayment'
            ORDER BY PaymentNumber;
            """,connection);
        Scope(command,user);
        command.Parameters.AddWithValue("@Id",documentId);var values=new List<ReturnableSalePayment>();
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        while(await reader.ReadAsync(cancellationToken))
        {var amount=reader.GetDecimal(2);var refunded=reader.GetDecimal(3);values.Add(new(reader.GetInt32(0),reader.GetString(1),amount,refunded,decimal.Max(0,amount-refunded),reader.IsDBNull(4)?null:reader.GetString(4),reader.IsDBNull(5)?null:reader.GetString(5),reader.IsDBNull(6)?null:reader.GetGuid(6)));}
        return values;
    }

    private static async Task<IReadOnlyList<ReturnableSaleLine>> LoadLinesAsync(
        SqlConnection connection,Guid documentId,CancellationToken cancellationToken)
    {
        await using var command=new SqlCommand("""
            SELECT l.LineNumber,l.ProductId,COALESCE(p.ProductCode,N''),p.Reference,l.Description,
                   l.Quantity,COALESCE(SUM(r.Quantity),0),l.UnitPrice,l.DiscountAmount,l.TaxCode,
                   l.TaxRate,l.UntaxedAmount,l.TaxAmount,l.LineTotal,
                   COALESCE((SELECT STRING_AGG(pb.Barcode,N' ')
                             FROM dbo.ProductBarcodes pb
                             WHERE pb.ProductId=l.ProductId AND pb.IsActive=1),N''),
                   COALESCE(SUM(r.LineTotal),0),
                   CAST(MAX(CASE WHEN r.InventoryDisposition=N'ValueAdjustment' THEN 1 ELSE 0 END) AS bit)
            FROM dbo.SalesDocumentLines l
            INNER JOIN dbo.Products p ON p.ProductId=l.ProductId
            LEFT JOIN dbo.SalesReturnLines r ON r.OriginalDocumentId=l.DocumentId
              AND r.OriginalLineNumber=l.LineNumber
            WHERE l.DocumentId=@Id
            GROUP BY l.LineNumber,l.ProductId,p.ProductCode,p.Reference,l.Description,l.Quantity,
                     l.UnitPrice,l.DiscountAmount,l.TaxCode,l.TaxRate,l.UntaxedAmount,l.TaxAmount,l.LineTotal
            ORDER BY l.LineNumber;
            """,connection);
        command.Parameters.AddWithValue("@Id",documentId);var values=new List<ReturnableSaleLine>();
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        while(await reader.ReadAsync(cancellationToken))
        {var sold=reader.GetDecimal(5);var returned=reader.GetDecimal(6);values.Add(new(reader.GetInt32(0),reader.GetGuid(1),reader.GetString(2),reader.IsDBNull(3)?null:reader.GetString(3),reader.GetString(4),sold,returned,decimal.Max(0,sold-returned),reader.GetDecimal(7),reader.GetDecimal(8),reader.GetString(9),reader.GetDecimal(10),reader.GetDecimal(11),reader.GetDecimal(12),reader.GetDecimal(13),reader.GetString(14),reader.GetDecimal(15),reader.GetBoolean(16)));}
        return values;
    }

    private static async Task<IReadOnlyList<ReturnableSaleCharge>> LoadChargesAsync(
        SqlConnection connection, Guid documentId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            SELECT charge.AppliedChargeId,charge.Code,charge.Name,charge.Amount,
                   charge.InvoicedAmount,charge.ExpenseAmount,
                   CAST(CASE WHEN returned.AppliedChargeId IS NULL THEN 0 ELSE 1 END AS bit),
                   expense.Status
            FROM dbo.DocumentProcessingPayloads payload
            CROSS APPLY OPENJSON(payload.PayloadJson,N'$.charges') WITH(
              AppliedChargeId uniqueidentifier N'$.appliedChargeId',
              Code nvarchar(32) N'$.code',Name nvarchar(120) N'$.name',
              Amount decimal(19,4) N'$.amount',InvoicedAmount decimal(19,4) N'$.invoicedAmount',
              ExpenseAmount decimal(19,4) N'$.expenseAmount') charge
            LEFT JOIN dbo.SalesReturnCharges returned
              ON returned.AppliedChargeId=charge.AppliedChargeId
            JOIN dbo.Expenses expense ON expense.ExpenseId=charge.AppliedChargeId
              AND expense.SourceInvoiceId=payload.DocumentId AND expense.BusinessId=payload.BusinessId
            WHERE payload.DocumentId=@Id AND payload.DocumentType IN(N'SalesInvoice',N'SalesReceipt')
            ORDER BY charge.Name,charge.AppliedChargeId;
            """, connection);
        command.Parameters.AddWithValue("@Id", documentId);
        var values = new List<ReturnableSaleCharge>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            values.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetBoolean(6), reader.GetString(7)));
        return values;
    }

    private static void Scope(SqlCommand command,SalesReturnUserIdentity user)
    {
        command.Parameters.AddWithValue("@TenantId",user.TenantId);
        command.Parameters.AddWithValue("@BusinessId",user.BusinessId);
    }
}
