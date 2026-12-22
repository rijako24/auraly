using System.Data;
using System.Text.Json;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Purchasing;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed record SalesReportingSqlSession(
    SqlConnection Connection,
    SqlTransaction Transaction,
    bool IsRebuild = false);

/// <summary>
/// Maintains the sales read model within the canonical reporting transaction.
/// The writer is deliberately idempotent at source-document level and never reads this model
/// to make operational, inventory, fiscal or accounting decisions.
/// </summary>
public sealed partial class SqlSalesReportingProjectionWriter(
    IAuralyIdGenerator ids,
    TimeProvider timeProvider)
{
    public const short ProjectionVersion = 6;

    // Full-business maintenance includes logged deletes and aggregate writes.
    // Azure SQL S1 needs about 150 seconds for the verified historical reset;
    // ordinary per-document projection commands keep their existing timeout.
    internal const int RebuildCommandTimeoutSeconds = 600;

    internal async Task ProjectSaleAsync(
        SalesReportingSqlSession session,
        SalesReportingSaleSource value,
        CancellationToken cancellationToken)
    {
        var localDate = await ResolveLocalDateAsync(
            session, value.BusinessId, value.CommercialSnapshot.IssuedAt, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var seller = await ResolveSellerAttributionAsync(session, value, cancellationToken);
        var recognizedCost = await InsertSaleLineFactsAsync(
            session, value, seller.SellerId, localDate.Date, now, cancellationToken,localDate.Hour);

        await InsertSaleDocumentAsync(
            session, value, seller, localDate, recognizedCost, now, cancellationToken);
        await InsertSalePaymentFactsAsync(session, value, localDate.Date, now, cancellationToken);
        var paymentDelta=await RefreshSalePaymentFactsAsync(session,value.TenantId,value.BusinessId,[value.DocumentId],false,now,cancellationToken);
        await InsertSaleTaxFactsAsync(session, value, localDate.Date, now, cancellationToken,localDate.Hour);
        await ApplyDimensionDeltasAsync(session,value.BusinessId,value.DocumentId,value.CommercialSnapshot.DocumentType,1,now,cancellationToken,
            value.TenantId,localDate.Date);

        var discount = value.Lines.Sum(line => line.DiscountAmount);
        var gross = value.CommercialSnapshot.UntaxedAmount + discount;
        var credit = value.Credit?.Amount ?? 0m;
        var reportedTotal = value.CommercialSnapshot.PayableAmount;
        await ApplyDailyDeltaAsync(
            session, value.BusinessId, localDate.Date,
            documentCount: 1,
            unitsSold: value.Lines.Sum(line => line.Quantity),
            unitsReturned: 0,
            grossSales: gross,
            discounts: discount,
            returns: 0,
            netUntaxed: value.CommercialSnapshot.UntaxedAmount,
            netTax: value.CommercialSnapshot.TaxAmount,
            netTotal: reportedTotal,
            netCost: recognizedCost.Amount,
            grossProfit: value.CommercialSnapshot.UntaxedAmount - recognizedCost.Amount,
            creditSales: credit+paymentDelta.Credit,
            collected: value.Payments.Sum(payment => payment.CollectedAmount)+paymentDelta.Collected,
            refunded: 0,
            now, cancellationToken,unknownCostDocumentCount:recognizedCost.Complete?0:1);
        await RefreshProductRotationAsync(session, value.BusinessId, value.DocumentId,
            value.CommercialSnapshot.DocumentType, localDate.Date, now, cancellationToken);
        await UpdateCheckpointAsync(
            session, value.BusinessId, value.DocumentId,
            value.CommercialSnapshot.DocumentType, now, cancellationToken);
    }

    public async Task ProjectReturnAsync(
        SalesReportingSqlSession session,
        SalesReturnDocumentPayload value,
        CancellationToken cancellationToken)
    {
        var localDate = await ResolveLocalDateAsync(
            session, value.BusinessId, value.ReturnedAt, cancellationToken);
        var original = await ReadOriginalSaleDimensionsAsync(
            session, value.BusinessId, value.OriginalDocumentId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var returnedCost = await InsertReturnLineFactsAsync(
            session, value, original, localDate.Date, now, cancellationToken,localDate.Hour);

        await UpdateReturnedDocumentAsync(
            session, value, returnedCost.Amount, now, cancellationToken);
        await InsertReturnPaymentFactAsync(session, value, localDate.Date, now, cancellationToken);
        await InsertReturnTaxFactsAsync(session, value, localDate.Date, now, cancellationToken,localDate.Hour);
        await ApplyDimensionDeltasAsync(session,value.BusinessId,value.ReturnId,SalesReturnDocumentTypes.SalesReturn,0,now,cancellationToken,
            value.TenantId,localDate.Date);

        var discount = value.Lines.Sum(line => line.DiscountAmount);
        await ApplyDailyDeltaAsync(
            session, value.BusinessId, localDate.Date,
            documentCount: 0,
            unitsSold: 0,
            unitsReturned: value.Lines.Sum(line => line.Quantity),
            grossSales: 0,
            discounts: 0,
            returns: value.UntaxedAmount,
            netUntaxed: -value.UntaxedAmount,
            netTax: -value.TaxAmount,
            netTotal: -value.TotalAmount,
            netCost: -returnedCost.Amount,
            grossProfit: returnedCost.Amount - value.UntaxedAmount,
            creditSales: 0,
            collected: 0,
            refunded: value.RefundAmount,
            now, cancellationToken,unknownCostDocumentCount:returnedCost.Complete?0:1);
        await RefreshProductRotationAsync(session, value.BusinessId, value.ReturnId,
            SalesReturnDocumentTypes.SalesReturn, localDate.Date, now, cancellationToken);
        await UpdateCheckpointAsync(
            session, value.BusinessId, value.ReturnId,
            SalesReturnDocumentTypes.SalesReturn, now, cancellationToken);
    }

    public Task ProjectGoodsReceiptAsync(
        SalesReportingSqlSession session,
        GoodsReceiptDocumentPayload value,
        CancellationToken cancellationToken) =>
        ProjectPurchaseAsync(
            session, value.TenantId, value.BusinessId, value.DocumentId,
            "GoodsReceipt", null, value.DocumentNumber, value.ReceivedAt,
            value.SupplierId, value.SupplierNameSnapshot, value.WarehouseId,
            value.WarehouseNameSnapshot, value.CurrencyCode, value.NetAmount,
            value.TaxAmount, value.GrandTotal,value.ExchangeRate,
            value.CurrencyCode=="COP"?value.NetAmount:value.FunctionalNetAmount,
            value.CurrencyCode=="COP"?value.TaxAmount:value.FunctionalTaxAmount,
            value.CurrencyCode=="COP"?value.GrandTotal:value.FunctionalGrandTotal,
            value.Lines.Select(line => new PurchaseProjectionLine(
                line.LineNumber, null, line.ProductId, line.Description,
                line.Quantity, line.UnitCost, line.DiscountAmount,
                line.NetAmount, line.TaxAmount, line.LineTotal,
                value.CurrencyCode=="COP"?line.NetAmount:line.FunctionalNetAmount,
                value.CurrencyCode=="COP"?line.TaxAmount:line.FunctionalTaxAmount,
                value.CurrencyCode=="COP"?line.LineTotal:line.FunctionalLineTotal)).ToArray(),
            1, cancellationToken);

    public Task ProjectPurchaseReturnAsync(
        SalesReportingSqlSession session,
        PurchaseReturnDocumentPayload value,
        CancellationToken cancellationToken) =>
        ProjectPurchaseAsync(
            session, value.TenantId, value.BusinessId, value.ReturnId,
            "PurchaseReturn", value.OriginalGoodsReceiptId, value.DocumentNumber,
            value.ReturnedAt, value.SupplierId, value.SupplierNameSnapshot,
            value.WarehouseId, value.WarehouseNameSnapshot, value.CurrencyCode,
            value.NetAmount, value.TaxAmount, value.TotalAmount,1,value.NetAmount,value.TaxAmount,value.TotalAmount,
            value.Lines.Select(line => new PurchaseProjectionLine(
                line.LineNumber, line.OriginalLineNumber, line.ProductId,
                line.Description, line.Quantity, line.UnitCost,
                line.DiscountAmount, line.NetAmount, line.TaxAmount,
                line.LineTotal,line.NetAmount,line.TaxAmount,line.LineTotal)).ToArray(), -1, cancellationToken, value.ReplacesReturnId);

    private async Task ProjectPurchaseAsync(
        SalesReportingSqlSession session,
        Guid tenantId,
        Guid businessId,
        Guid documentId,
        string documentType,
        Guid? originalReceiptId,
        string documentNumber,
        DateTimeOffset occurredAt,
        Guid supplierId,
        string? supplierName,
        Guid? warehouseId,
        string? warehouseName,
        string currencyCode,
        decimal net,
        decimal tax,
        decimal total,decimal exchangeRate,decimal functionalNet,decimal functionalTax,decimal functionalTotal,
        IReadOnlyList<PurchaseProjectionLine> lines,
        int sign,
        CancellationToken cancellationToken, Guid? previousReturnId = null)
    {
        if(exchangeRate<=0 || (currencyCode!="COP" && ((total>0&&functionalTotal<=0)||originalReceiptId is not null)))
            throw new InvalidOperationException("La compra no contiene importes funcionales y tasa de cambio válidos para reporting.");
        var discount = documentType == "PurchaseReturn" && originalReceiptId is null && warehouseId is null &&
            lines.Count == 0 && functionalTotal == functionalNet && functionalTax == 0 && total > 0 && total == functionalTotal;
        if (!discount && (warehouseId is null || lines.Sum(line=>line.FunctionalNet)!=functionalNet ||
            lines.Sum(line=>line.FunctionalTax)!=functionalTax || lines.Sum(line=>line.FunctionalTotal)!=functionalTotal))
            throw new InvalidOperationException("Los importes funcionales de la compra no concilian con sus líneas.");
        var local = await ResolveLocalDateAsync(
            session, businessId, occurredAt, cancellationToken);
        var names = await ResolvePurchaseNamesAsync(
            session, supplierId, warehouseId, supplierName, warehouseName,
            cancellationToken);
        await using (var document = new SqlCommand("""
            IF @PreviousReturn IS NOT NULL
            BEGIN
              DELETE reporting.PurchaseReportLineFacts
                WHERE BusinessId=@Business AND TenantId=@Tenant AND SourceDocumentType=N'PurchaseReturn'
                  AND SourceDocumentId=@PreviousReturn;
              DELETE reporting.PurchaseReportDocuments
                WHERE BusinessId=@Business AND TenantId=@Tenant AND SourceDocumentType=N'PurchaseReturn'
                  AND SourceDocumentId=@PreviousReturn;
              IF @@ROWCOUNT<>1 THROW 51684,N'Falta proyectar la nota crédito original.',1;
            END;
            INSERT reporting.PurchaseReportDocuments
              (SourceDocumentId,TenantId,BusinessId,SourceDocumentType,OriginalGoodsReceiptId,
               DocumentNumber,OccurredAt,BusinessLocalDate,TimeZoneId,SupplierId,SupplierName,
               WarehouseId,WarehouseName,CurrencyCode,NetAmount,TaxAmount,TotalAmount,
               ProjectionVersion,ProjectedAt,FunctionalNetAmount,FunctionalTaxAmount,FunctionalTotalAmount,ExchangeRate)
            VALUES(@Id,@Tenant,@Business,@Type,@Original,@Number,@At,@Date,@TimeZone,
               @Supplier,@SupplierName,@Warehouse,@WarehouseName,@Currency,@Net,@Tax,@Total,
               @Version,SYSDATETIMEOFFSET(),@FunctionalNet,@FunctionalTax,@FunctionalTotal,@ExchangeRate);
            """, session.Connection, session.Transaction))
        {
            document.Parameters.AddWithValue("@Id", documentId);
            document.Parameters.AddWithValue("@Tenant", tenantId);
            document.Parameters.AddWithValue("@Business", businessId);
            document.Parameters.AddWithValue("@Type", documentType);
            document.Parameters.AddWithValue("@Original", (object?)originalReceiptId ?? DBNull.Value);
            document.Parameters.AddWithValue("@Number", documentNumber);
            document.Parameters.AddWithValue("@At", occurredAt);
            document.Parameters.Add("@Date", SqlDbType.Date).Value = local.Date.ToDateTime(TimeOnly.MinValue);
            document.Parameters.AddWithValue("@TimeZone", local.TimeZoneId);
            document.Parameters.AddWithValue("@Supplier", supplierId);
            document.Parameters.Add("@PreviousReturn",SqlDbType.UniqueIdentifier).Value=(object?)previousReturnId ?? DBNull.Value;
            document.Parameters.AddWithValue("@SupplierName", names.Supplier);
            document.Parameters.Add("@Warehouse", SqlDbType.UniqueIdentifier).Value = (object?)warehouseId ?? DBNull.Value;
            document.Parameters.Add("@WarehouseName", SqlDbType.NVarChar, 200).Value = discount ? DBNull.Value : names.Warehouse;
            document.Parameters.AddWithValue("@Currency", currencyCode);
            AddDecimal(document, "@Net", sign * net, 19, 4);
            AddDecimal(document, "@Tax", sign * tax, 19, 4);
            AddDecimal(document, "@Total", sign * total, 19, 4);
            AddDecimal(document,"@FunctionalNet",sign*functionalNet,19,4);AddDecimal(document,"@FunctionalTax",sign*functionalTax,19,4);
            AddDecimal(document,"@FunctionalTotal",sign*functionalTotal,19,4);AddDecimal(document,"@ExchangeRate",exchangeRate,19,6);
            document.Parameters.AddWithValue("@Version", ProjectionVersion);
            await document.ExecuteNonQueryAsync(cancellationToken);
        }

        if (discount) return;
        var itemsSql = """
            INSERT reporting.PurchaseReportLineFacts
              (PurchaseFactId,TenantId,BusinessId,SourceDocumentId,SourceDocumentType,
               SourceLineNumber,OriginalGoodsReceiptId,OriginalLineNumber,OccurredAt,
               BusinessLocalDate,SupplierId,SupplierName,WarehouseId,WarehouseName,
               ProductId,ProductName,Quantity,UnitCost,DiscountAmount,NetAmount,TaxAmount,
               TotalAmount,CurrencyCode,ProjectionVersion,ProjectedAt,FunctionalNetAmount,FunctionalTaxAmount,FunctionalTotalAmount,ExchangeRate,CategoryHierarchyJson)
            SELECT line.FactId,@Tenant,@Business,@Document,@Type,line.LineNumber,@Original,
               line.OriginalLineNumber,@At,@Date,@Supplier,@SupplierName,@Warehouse,@WarehouseName,
               line.ProductId,line.ProductName,line.Quantity,line.UnitCost,line.Discount,line.Net,line.Tax,line.Total,
               @Currency,@Version,SYSDATETIMEOFFSET(),line.FunctionalNet,line.FunctionalTax,line.FunctionalTotal,@ExchangeRate,
               CASE WHEN @Original IS NULL THEN sourceLine.CategoryHierarchySnapshotJson ELSE originalLine.CategoryHierarchyJson END
            FROM OPENJSON(@LinesJson) WITH(FactId uniqueidentifier,LineNumber int,OriginalLineNumber int,
              ProductId uniqueidentifier,ProductName nvarchar(max),Quantity decimal(19,6),UnitCost decimal(19,6),
              Discount decimal(19,4),Net decimal(19,4),Tax decimal(19,4),Total decimal(19,4),FunctionalNet decimal(19,4),FunctionalTax decimal(19,4),FunctionalTotal decimal(19,4)) line
            LEFT JOIN dbo.GoodsReceiptLines sourceLine ON @Original IS NULL AND sourceLine.GoodsReceiptId=@Document AND sourceLine.LineNumber=line.LineNumber
            LEFT JOIN reporting.PurchaseReportLineFacts originalLine ON @Original IS NOT NULL AND originalLine.SourceDocumentId=@Original
              AND originalLine.SourceDocumentType=N'GoodsReceipt' AND originalLine.SourceLineNumber=line.OriginalLineNumber
              AND originalLine.TenantId=@Tenant AND originalLine.BusinessId=@Business;
            IF @@ROWCOUNT<>@LineCount THROW 51606,N'No fue posible guardar todas las partidas de la proyección de compras.',1;
            """;
        // The initial projection can run after a revision without another database trip.
        if (documentType == "GoodsReceipt")
            itemsSql += "\nDECLARE @ReceiptId uniqueidentifier=@Document,@BusinessId uniqueidentifier=@Business,@TenantId uniqueidentifier=@Tenant;\n" +
                RefreshGoodsReceiptAmountsSql;
        await using (var items = new SqlCommand(itemsSql, session.Connection, session.Transaction))
        {
            items.Parameters.AddWithValue("@Tenant", tenantId);
            items.Parameters.AddWithValue("@Business", businessId);
            items.Parameters.AddWithValue("@Document", documentId);
            items.Parameters.AddWithValue("@Type", documentType);
            items.Parameters.AddWithValue("@Original", (object?)originalReceiptId ?? DBNull.Value);
            items.Parameters.AddWithValue("@At", occurredAt);
            items.Parameters.Add("@Date", SqlDbType.Date).Value = local.Date.ToDateTime(TimeOnly.MinValue);
            items.Parameters.AddWithValue("@Supplier", supplierId);
            items.Parameters.AddWithValue("@SupplierName", names.Supplier);
            items.Parameters.AddWithValue("@Warehouse", warehouseId);
            items.Parameters.AddWithValue("@WarehouseName", names.Warehouse);
            items.Parameters.AddWithValue("@Currency", currencyCode);
            items.Parameters.AddWithValue("@Version", ProjectionVersion);
            AddDecimal(items,"@ExchangeRate",exchangeRate,19,6);
            items.Parameters.AddWithValue("@LineCount", lines.Count);
            items.Parameters.Add("@LinesJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(lines.Select(line => new
            {
                FactId = ids.NewId(), line.LineNumber, line.OriginalLineNumber, line.ProductId, line.ProductName,
                Quantity = sign * line.Quantity, line.UnitCost, Discount = sign * line.Discount,
                Net = sign * line.Net, Tax = sign * line.Tax, Total = sign * line.Total,FunctionalNet=sign*line.FunctionalNet,FunctionalTax=sign*line.FunctionalTax,FunctionalTotal=sign*line.FunctionalTotal
            }));
            await items.ExecuteNonQueryAsync(cancellationToken);
        }
        await UpdateCheckpointAsync(
            session, businessId, documentId, documentType,
            timeProvider.GetUtcNow(), cancellationToken);
    }

    private const string RefreshGoodsReceiptAmountsSql = """
            IF NOT EXISTS (SELECT 1 FROM purchasing.GoodsReceiptCostRevisions revision
                WHERE revision.GoodsReceiptId=@ReceiptId AND revision.BusinessId=@BusinessId
                  AND revision.Status=N'Processed') RETURN;

            UPDATE report SET NetAmount=receipt.NetAmount,TaxAmount=receipt.TaxAmount,
                TotalAmount=receipt.GrandTotal,FunctionalNetAmount=receipt.FunctionalNetAmount,
                FunctionalTaxAmount=receipt.FunctionalTaxAmount,FunctionalTotalAmount=receipt.FunctionalGrandTotal
            FROM reporting.PurchaseReportDocuments report
            JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=report.SourceDocumentId
              AND receipt.BusinessId=report.BusinessId
            WHERE report.TenantId=@TenantId AND report.BusinessId=@BusinessId
              AND report.SourceDocumentId=@ReceiptId AND report.SourceDocumentType=N'GoodsReceipt';

            UPDATE fact SET Quantity=line.Quantity,UnitCost=line.UnitCost,DiscountAmount=line.DiscountAmount,
                NetAmount=line.NetAmount,TaxAmount=line.TaxAmount,TotalAmount=line.LineTotal,
                FunctionalNetAmount=line.FunctionalNetAmount,FunctionalTaxAmount=line.FunctionalTaxAmount,
                FunctionalTotalAmount=line.FunctionalLineTotal
            FROM reporting.PurchaseReportLineFacts fact
            JOIN dbo.GoodsReceiptLines line ON line.GoodsReceiptId=fact.SourceDocumentId
              AND line.LineNumber=fact.SourceLineNumber
            WHERE fact.TenantId=@TenantId AND fact.BusinessId=@BusinessId
              AND fact.SourceDocumentId=@ReceiptId AND fact.SourceDocumentType=N'GoodsReceipt';

            DELETE fact FROM reporting.PurchaseReportLineFacts fact
            JOIN dbo.GoodsReceiptLines line ON line.GoodsReceiptId=fact.SourceDocumentId
              AND line.LineNumber=fact.SourceLineNumber AND line.IsRemoved=1
            WHERE fact.TenantId=@TenantId AND fact.BusinessId=@BusinessId
              AND fact.SourceDocumentId=@ReceiptId AND fact.SourceDocumentType=N'GoodsReceipt';

            INSERT reporting.PurchaseReportLineFacts
              (PurchaseFactId,TenantId,BusinessId,SourceDocumentId,SourceDocumentType,SourceLineNumber,
               OccurredAt,BusinessLocalDate,SupplierId,SupplierName,WarehouseId,WarehouseName,ProductId,
               ProductName,Quantity,UnitCost,DiscountAmount,NetAmount,TaxAmount,TotalAmount,CurrencyCode,
               ProjectionVersion,ProjectedAt,FunctionalNetAmount,FunctionalTaxAmount,FunctionalTotalAmount,
               ExchangeRate,CategoryHierarchyJson)
            SELECT NEWID(),report.TenantId,report.BusinessId,report.SourceDocumentId,report.SourceDocumentType,
              line.LineNumber,report.OccurredAt,report.BusinessLocalDate,report.SupplierId,report.SupplierName,
              report.WarehouseId,report.WarehouseName,line.ProductId,line.DescriptionSnapshot,line.Quantity,
              line.UnitCost,line.DiscountAmount,line.NetAmount,line.TaxAmount,line.LineTotal,report.CurrencyCode,
              report.ProjectionVersion,SYSDATETIMEOFFSET(),line.FunctionalNetAmount,line.FunctionalTaxAmount,
              line.FunctionalLineTotal,report.ExchangeRate,line.CategoryHierarchySnapshotJson
            FROM reporting.PurchaseReportDocuments report
            JOIN dbo.GoodsReceiptLines line ON line.GoodsReceiptId=report.SourceDocumentId AND line.IsRemoved=0
            WHERE report.TenantId=@TenantId AND report.BusinessId=@BusinessId
              AND report.SourceDocumentId=@ReceiptId AND report.SourceDocumentType=N'GoodsReceipt'
              AND NOT EXISTS (SELECT 1 FROM reporting.PurchaseReportLineFacts fact WITH(UPDLOCK,HOLDLOCK)
                WHERE fact.SourceDocumentId=report.SourceDocumentId AND fact.SourceDocumentType=report.SourceDocumentType
                  AND fact.SourceLineNumber=line.LineNumber);
            """;

    public async Task RefreshGoodsReceiptAmountsAsync(SalesReportingSqlSession session, Guid tenantId,
        Guid businessId, Guid receiptId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(RefreshGoodsReceiptAmountsSql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@ReceiptId", receiptId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<(string Supplier, string Warehouse)> ResolvePurchaseNamesAsync(
        SalesReportingSqlSession session,
        Guid supplierId,
        Guid? warehouseId,
        string? supplierName,
        string? warehouseName,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            SELECT supplier.Name,warehouse.Name
            FROM dbo.Suppliers supplier
            LEFT JOIN dbo.Warehouses warehouse ON warehouse.WarehouseId=@WarehouseId
            WHERE supplier.SupplierId=@SupplierId AND (@WarehouseId IS NULL OR warehouse.WarehouseId IS NOT NULL);
            """, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@SupplierId", supplierId);
        command.Parameters.Add("@WarehouseId", SqlDbType.UniqueIdentifier).Value = (object?)warehouseId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) &&
            (supplierName is null || warehouseName is null))
            throw new InvalidOperationException(
                "No fue posible resolver los datos de la compra para proyectarla.");
        return (supplierName ?? reader.GetString(0), warehouseName ?? (warehouseId is null ? string.Empty : reader.GetString(1)));
    }

    private sealed record PurchaseProjectionLine(
        int LineNumber,
        int? OriginalLineNumber,
        Guid ProductId,
        string ProductName,
        decimal Quantity,
        decimal UnitCost,
        decimal Discount,
        decimal Net,
        decimal Tax,
        decimal Total,decimal FunctionalNet,decimal FunctionalTax,decimal FunctionalTotal);

    private static async Task<(DateOnly Date, string TimeZoneId,byte Hour)> ResolveLocalDateAsync(
        SalesReportingSqlSession session,
        Guid businessId,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT TimeZone FROM dbo.Businesses WHERE BusinessId=@BusinessId;";
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        var timeZoneId = (string?)await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("La sede de la proyección no existe.");
        TimeZoneInfo timeZone;
        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException exception)
        {
            throw new InvalidOperationException(
                $"Business time zone '{timeZoneId}' is not available on this host.", exception);
        }
        var local = TimeZoneInfo.ConvertTime(occurredAt, timeZone);
        return (DateOnly.FromDateTime(local.Date), timeZoneId,(byte)local.Hour);
    }

    private static async Task<SellerAttribution> ResolveSellerAttributionAsync(
        SalesReportingSqlSession session,
        SalesReportingSaleSource value,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT SellerIdSnapshot,COALESCE(SellerNameSnapshot,N'Sin vendedor')
            FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId AND AttributionSnapshotVersion>0
            UNION ALL
            SELECT seller.SellerId,
              COALESCE(NULLIF(party.DisplayName,N''),NULLIF(party.LegalName,N''),
                       NULLIF(CONCAT(party.FirstName,N' ',party.LastName),N' '),seller.Code)
            FROM dbo.CommerceSellers seller
            INNER JOIN dbo.Parties party ON party.PartyId=seller.PartyId
            LEFT JOIN dbo.AppUsers app ON app.PartyId=seller.PartyId
            LEFT JOIN dbo.Orders sourceOrder
              ON sourceOrder.OrderId=@SourceOrderId AND sourceOrder.BusinessId=@BusinessId
            WHERE NOT EXISTS(SELECT 1 FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId AND AttributionSnapshotVersion>0)
              AND seller.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId)
              AND ((@SourceOrderId IS NOT NULL AND seller.SellerId=sourceOrder.SellerId)
                OR (@SourceOrderId IS NULL AND app.UserId=@SoldByUserId))
            ;
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@SourceOrderId", (object?)value.SourceOrderId ?? DBNull.Value);
        command.Parameters.AddWithValue("@DocumentId", value.DocumentId);
        command.Parameters.AddWithValue("@SoldByUserId", value.SoldByUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var result = new SellerAttribution(reader.IsDBNull(0)?null:reader.GetGuid(0),reader.GetString(1));
            if(await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("La venta tiene una atribución de vendedor ambigua.");
            return result;
        }

        return new SellerAttribution(null, "Sin vendedor");
    }

    private sealed record SellerAttribution(Guid? SellerId, string SellerName);

    private async Task InsertSaleDocumentAsync(
        SalesReportingSqlSession session,
        SalesReportingSaleSource value,
        SellerAttribution seller,
        (DateOnly Date, string TimeZoneId,byte Hour) localDate,
        DocumentCostProjection recognizedCost,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        const string sql = """
            DECLARE @ReturnedUntaxed decimal(19,4)=0,@ReturnedTax decimal(19,4)=0,
              @ReturnedTotal decimal(19,4)=0,@ReturnedCost decimal(19,4)=0;
            IF @IsRebuild=1
            BEGIN
              SELECT @ReturnedUntaxed=ReturnedUntaxedAmount,@ReturnedTax=ReturnedTaxAmount,
                @ReturnedTotal=ReturnedTotalAmount,@ReturnedCost=ReturnedCostAmount
              FROM reporting.SalesReportDocuments WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId AND TenantId=@TenantId;
              DELETE reporting.SalesReportDocuments WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId AND TenantId=@TenantId;
            END;
            INSERT reporting.SalesReportDocuments
            (
              DocumentId,TenantId,BusinessId,DocumentType,DocumentNumber,FiscalNumber,
              IssuedAt,BusinessLocalDate,TimeZoneId,WarehouseId,WarehouseName,WorkSessionId,SellerId,SellerName,
              CustomerId,PartySiteId,CustomerIdentification,CustomerName,SourceMode,FiscalStatus,
              CurrencyCode,GrossAmount,DiscountAmount,UntaxedAmount,TaxAmount,TotalAmount,RoundingAdjustmentAmount,
              CreditAmount,CollectedAmount,RestaurantTipAmount,RecognizedCostAmount,ProjectionVersion,BilledByUserId,BilledByName,AttributionSnapshotVersion,
              SourcePayloadHash,ProjectedAt,ProductQuantity,MissingCostLineCount,BusinessLocalHour,TableId,TableName,
              ReturnedUntaxedAmount,ReturnedTaxAmount,ReturnedTotalAmount,ReturnedCostAmount
            )
            SELECT d.DocumentId,@TenantId,d.BusinessId,d.DocumentType,d.DocumentNumber,d.FiscalNumber,
                   d.IssuedAt,@LocalDate,@TimeZoneId,d.WarehouseId,COALESCE(d.WarehouseNameSnapshot,w.Name),d.WorkSessionId,@SellerId,@SellerName,
                   d.CustomerId,d.CustomerPartySiteId,d.CustomerIdentification,
                   COALESCE(d.CustomerNameSnapshot,@CustomerName,NULLIF(p.DisplayName,N''),NULLIF(p.LegalName,N''),
                            NULLIF(CONCAT(p.FirstName,N' ',p.LastName),N' '),N'Consumidor final'),
                   d.SourceMode,d.FiscalStatus,@Currency,@Gross,@Discount,d.UntaxedAmount,
                   d.TaxAmount,d.PayableAmount,@Rounding,d.CreditAmount,@Collected,@RestaurantTip,@Cost,@Version,d.SoldByUserId,d.SoldByNameSnapshot,d.AttributionSnapshotVersion,
                   d.PayloadHash,@ProjectedAt,@ProductQuantity,@MissingCostLines,@LocalHour,d.TableId,d.TableNameSnapshot,
                   @ReturnedUntaxed,@ReturnedTax,@ReturnedTotal,@ReturnedCost
            FROM dbo.SalesDocuments d
            INNER JOIN dbo.Warehouses w ON w.WarehouseId=d.WarehouseId
            LEFT JOIN dbo.Customers c ON c.CustomerId=d.CustomerId
            LEFT JOIN dbo.Parties p ON p.PartyId=c.PartyId
            WHERE d.DocumentId=@DocumentId AND d.BusinessId=@BusinessId;
            SELECT @@ROWCOUNT;
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", value.DocumentId);
        command.Parameters.AddWithValue("@IsRebuild", session.IsRebuild);
        command.Parameters.AddWithValue("@TenantId", value.TenantId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@LocalDate", localDate.Date.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@TimeZoneId", localDate.TimeZoneId);
        command.Parameters.AddWithValue("@Currency", value.UblSnapshot?.CurrencyCode ?? "COP");
        command.Parameters.AddWithValue("@CustomerName", (object?)value.UblSnapshot?.Customer.RegistrationName ?? DBNull.Value);
        command.Parameters.AddWithValue("@SellerId", (object?)seller.SellerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@SellerName", seller.SellerName);
        AddDecimal(command, "@Gross", value.CommercialSnapshot.UntaxedAmount + value.Lines.Sum(x => x.DiscountAmount), 19, 4);
        AddDecimal(command, "@Discount", value.Lines.Sum(x => x.DiscountAmount), 19, 4);
        AddDecimal(command, "@Rounding", value.CommercialSnapshot.PayableRoundingAmount, 19, 4);
        AddDecimal(command, "@Collected", value.Payments.Sum(x => x.CollectedAmount), 19, 4);
        AddDecimal(command, "@RestaurantTip", value.RestaurantTipAmount, 19, 4);
        command.Parameters.Add("@Cost",SqlDbType.Decimal).Value=recognizedCost.Complete?recognizedCost.Amount:DBNull.Value;
        AddDecimal(command,"@ProductQuantity",value.Lines.Sum(line=>line.Quantity),19,6);
        command.Parameters.AddWithValue("@MissingCostLines",recognizedCost.MissingLines);
        command.Parameters.AddWithValue("@LocalHour",localDate.Hour);
        command.Parameters["@Cost"].Precision=19;command.Parameters["@Cost"].Scale=4;
        command.Parameters.AddWithValue("@Version", ProjectionVersion);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 1)
            throw new InvalidOperationException("No fue posible proyectar la venta.");
    }

    private async Task<DocumentCostProjection> InsertSaleLineFactsAsync(
        SalesReportingSqlSession session,
        SalesReportingSaleSource value,
        Guid? sellerId,
        DateOnly localDate,
        DateTimeOffset now,
        CancellationToken cancellationToken,byte localHour)
    {
        const string sql = """
            DECLARE @InsertedCosts TABLE(Cost DECIMAL(19,4),Available BIT);
            INSERT reporting.SalesReportLineFacts
            (
              FactId,TenantId,BusinessId,SourceDocumentId,SourceDocumentType,SourceLineNumber,
              OriginalSaleDocumentId,OriginalLineNumber,MovementType,OccurredAt,BusinessLocalDate,BusinessLocalHour,
              WarehouseId,WorkSessionId,SellerId,CustomerId,PartySiteId,ProductId,ProductCode,ProductName,
              CategoryId,CategoryName,SupplierId,SupplierName,Quantity,GrossAmount,DiscountAmount,UntaxedAmount,TaxAmount,
              TotalAmount,RecognizedCostAmount,ProjectionVersion,ProjectedAt,
              WaiterPartyId,WaiterName,UnitCode,TaxCode,TaxRate,CompositionKind,CompositionDetailJson,CostAvailable,CategoryHierarchyJson
            )
            OUTPUT inserted.RecognizedCostAmount,inserted.CostAvailable INTO @InsertedCosts
            SELECT batch.FactId,@TenantId,@BusinessId,@DocumentId,@DocumentType,batch.LineNumber,
                   @DocumentId,batch.LineNumber,N'Sale',@OccurredAt,@LocalDate,@LocalHour,@WarehouseId,
                   @WorkSessionId,@SellerId,@CustomerId,@PartySiteId,p.ProductId,
                   CASE WHEN sourceLine.AttributionSnapshotVersion>0
                        THEN COALESCE(sourceLine.ProductCodeSnapshot,N'')
                        ELSE COALESCE(p.ProductCode,p.Sku,p.Reference,N'') END,
                   CASE WHEN sourceLine.AttributionSnapshotVersion>0
                        THEN COALESCE(sourceLine.ProductNameSnapshot,sourceLine.Description)
                        ELSE p.Name END,
                   CASE WHEN sourceLine.AttributionSnapshotVersion>0
                        THEN sourceLine.CategoryIdSnapshot ELSE p.ProductCategoryId END,
                   CASE WHEN sourceLine.AttributionSnapshotVersion>0
                        THEN sourceLine.CategoryNameSnapshot ELSE COALESCE(pc.Name,p.CategoryName) END,
                   CASE WHEN sourceLine.AttributionSnapshotVersion>0
                        THEN sourceLine.SupplierIdSnapshot ELSE supplier.SupplierId END,
                   CASE WHEN sourceLine.AttributionSnapshotVersion>0
                        THEN sourceLine.SupplierNameSnapshot ELSE supplier.Name END,
                   batch.Quantity,batch.Gross,batch.Discount,batch.Untaxed,batch.Tax,
                   batch.Total,sourceLine.RecognizedCostAmount,
                   @Version,@ProjectedAt,restaurant.WaiterPartyIdSnapshot,restaurant.WaiterNameSnapshot,
                   batch.UnitCode,batch.TaxCode,batch.TaxRate,COALESCE(sourceLine.CompositionKindSnapshot,frozenComposition.CompositionKind),
                   (SELECT consumption.IngredientProductId ProductId,component.ProductCodeSnapshot ProductCode,
                     component.ProductNameSnapshot ProductName,component.BaseUnitCodeSnapshot UnitCode,
                     consumption.Quantity,consumption.RecognizedCostAmount
                     FROM sales.RestaurantRecipeConsumptionLines consumption
                     LEFT JOIN catalog.ProductCompositionComponents component
                       ON component.ProductRecipeVersionId=COALESCE(sourceLine.ProductRecipeVersionId,restaurant.ProductRecipeVersionId)
                       AND component.IngredientProductId=consumption.IngredientProductId
                     WHERE consumption.DocumentId=@DocumentId AND consumption.SaleLineNumber=batch.LineNumber FOR JSON PATH,INCLUDE_NULL_VALUES),
                   CONVERT(BIT,1),
                   sourceLine.CategoryHierarchySnapshotJson
            FROM OPENJSON(@Lines) WITH
              (FactId uniqueidentifier,LineNumber int,ProductId uniqueidentifier,
               Quantity decimal(19,6),Gross decimal(19,4),Discount decimal(19,4),
               Untaxed decimal(19,4),Tax decimal(19,4),Total decimal(19,4),UnitCode nvarchar(24),
               TaxCode nvarchar(16),TaxRate decimal(9,6)) batch
            JOIN dbo.SalesDocumentLines sourceLine
              ON sourceLine.DocumentId=@DocumentId AND sourceLine.LineNumber=batch.LineNumber
                AND sourceLine.ProductId=batch.ProductId
                AND sourceLine.RecognizedCostAmount IS NOT NULL
            LEFT JOIN sales.RestaurantCheckoutLines restaurant
              ON restaurant.DocumentId=@DocumentId
             AND restaurant.LineNumber=batch.LineNumber
            LEFT JOIN catalog.ProductCompositionVersions frozenComposition
              ON frozenComposition.ProductRecipeVersionId=COALESCE(sourceLine.ProductRecipeVersionId,restaurant.ProductRecipeVersionId) AND frozenComposition.TenantId=@TenantId
            INNER JOIN dbo.Products p ON p.ProductId=batch.ProductId
            LEFT JOIN dbo.ProductCategories pc ON pc.ProductCategoryId=p.ProductCategoryId
            OUTER APPLY(SELECT TOP(1) s.SupplierId,s.Name FROM dbo.SupplierProducts sp
              INNER JOIN dbo.Suppliers s ON s.SupplierId=sp.SupplierId AND s.TenantId=@TenantId
              WHERE sp.ProductId=p.ProductId AND sp.TenantId=@TenantId AND sp.IsActive=1 AND s.IsActive=1
              ORDER BY sp.IsPrimary DESC,sp.CreatedAt,sp.SupplierProductId) supplier
            WHERE p.TenantId=@TenantId AND (sourceLine.DocumentId IS NULL OR sourceLine.ProductId=batch.ProductId);
            SELECT COUNT(*),COALESCE(SUM(Cost),0),COALESCE(MIN(CONVERT(int,Available)),1),COUNT_BIG(CASE WHEN Available=0 THEN 1 END) FROM @InsertedCosts;
            """;
        var unitsByLine = value.UblSnapshot?.Lines.ToDictionary(line=>line.LineNumber,line=>line.UnitCode);
        var lines = value.Lines.Select(line => new
        {
            FactId = ids.NewId(), line.LineNumber, line.ProductId, line.Quantity,
            line.TaxCode, line.TaxRate,
            Gross = line.UntaxedAmount + line.DiscountAmount, Discount = line.DiscountAmount,
            Untaxed = line.UntaxedAmount, Tax = line.TaxAmount, Total = line.LineTotal,
            UnitCode = unitsByLine?.GetValueOrDefault(line.LineNumber)
        }).ToArray();
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.Add("@Lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(lines);
        command.Parameters.AddWithValue("@Version", ProjectionVersion);
        command.Parameters.AddWithValue("@LocalHour", localHour);
        command.Parameters.AddWithValue("@TenantId", value.TenantId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@DocumentId", value.DocumentId);
        command.Parameters.AddWithValue("@DocumentType", value.CommercialSnapshot.DocumentType);
        command.Parameters.AddWithValue("@OccurredAt", value.CommercialSnapshot.IssuedAt);
        command.Parameters.AddWithValue("@LocalDate", localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@WarehouseId", value.WarehouseId);
        command.Parameters.AddWithValue("@WorkSessionId", value.WorkSessionId);
        command.Parameters.AddWithValue("@SellerId", (object?)sellerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@CustomerId", (object?)value.CustomerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@PartySiteId", (object?)value.CustomerPartySiteId ?? DBNull.Value);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        await using var inserted = await command.ExecuteReaderAsync(cancellationToken);
        if (!await inserted.ReadAsync(cancellationToken) || inserted.GetInt32(0) != lines.Length)
            throw new InvalidOperationException("La factura no conserva el costo histórico de todas sus líneas.");
        return new(inserted.GetDecimal(1),inserted.GetInt32(2)==1,inserted.GetInt64(3));
    }

    private sealed record DocumentCostProjection(decimal Amount,bool Complete,long MissingLines);

    private static async Task InsertSalePaymentFactsAsync(
        SalesReportingSqlSession session,
        SalesReportingSaleSource value,
        DateOnly localDate,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT reporting.SalesReportPaymentFacts
              (SourceDocumentId,SourceDocumentType,PaymentNumber,TenantId,BusinessId,
               BusinessLocalDate,MovementType,MethodCode,Amount,Reference,WorkSessionId,ProjectedAt)
            SELECT @DocumentId,@DocumentType,p.PaymentNumber,@TenantId,@BusinessId,@LocalDate,
                   p.MovementType,p.MethodCode,p.Amount,p.Reference,@WorkSessionId,@ProjectedAt
            FROM OPENJSON(@Payments) WITH
              (PaymentNumber int,MovementType nvarchar(24),MethodCode nvarchar(32),
               Amount decimal(19,4),Reference nvarchar(max)) p;
            """;
        var payments = value.Payments.Select(payment => new
        {
            payment.PaymentNumber, MovementType = "Payment", payment.MethodCode,
            Amount = payment.CollectedAmount, payment.Reference
        }).ToList();
        if (value.Credit is not null)
            payments.Add(new { PaymentNumber = 0, MovementType = "Credit", MethodCode = "Credit",
                value.Credit.Amount, Reference = (string?)null });
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", value.DocumentId);
        command.Parameters.AddWithValue("@DocumentType", value.CommercialSnapshot.DocumentType);
        command.Parameters.AddWithValue("@TenantId", value.TenantId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@LocalDate", localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@WorkSessionId", value.WorkSessionId);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        command.Parameters.Add("@Payments", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(payments);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != payments.Count)
            throw new InvalidOperationException("No fue posible proyectar todos los pagos de la venta.");
    }

    private static async Task InsertPaymentFactAsync(
        SalesReportingSqlSession session, string sql,
        Guid documentId, string documentType, int number, Guid tenantId, Guid businessId,
        DateOnly localDate, string movementType, string method, decimal amount,
        string? reference, Guid? workSessionId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@DocumentType", documentType);
        command.Parameters.AddWithValue("@Number", number);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@LocalDate", localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@MovementType", movementType);
        command.Parameters.AddWithValue("@Method", method);
        AddDecimal(command, "@Amount", amount, 19, 4);
        command.Parameters.AddWithValue("@Reference", (object?)reference ?? DBNull.Value);
        command.Parameters.AddWithValue("@WorkSessionId", (object?)workSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertSaleTaxFactsAsync(
        SalesReportingSqlSession session, SalesReportingSaleSource value,
        DateOnly localDate, DateTimeOffset now, CancellationToken cancellationToken,byte localHour) =>
        await InsertTaxFactsAsync(session, value.DocumentId, value.CommercialSnapshot.DocumentType,
            value.TenantId, value.BusinessId, localDate, value.Lines.Select(line =>
                new TaxFact(line.TaxCode, line.TaxRate, line.UntaxedAmount,
                    line.TaxAmount, line.LineTotal)).Concat((value.Charges ?? [])
                .Where(charge => charge.InvoicedAmount > 0).Select(charge =>
                    new TaxFact(charge.TaxCode, charge.TaxRate, charge.InvoicedUntaxedAmount,
                        charge.InvoicedTaxAmount, charge.InvoicedAmount))), 1m, now, cancellationToken,
            occurredAt:value.CommercialSnapshot.IssuedAt,localHour:localHour);

    private static async Task InsertReturnTaxFactsAsync(
        SalesReportingSqlSession session, SalesReturnDocumentPayload value,
        DateOnly localDate, DateTimeOffset now, CancellationToken cancellationToken,byte localHour) =>
        await InsertTaxFactsAsync(session, value.ReturnId, SalesReturnDocumentTypes.SalesReturn,
            value.TenantId, value.BusinessId, localDate, value.Lines.Select(line =>
                new TaxFact(line.TaxCode, line.TaxRate, line.UntaxedAmount,
                    line.TaxAmount, line.LineTotal)).Concat((value.Charges ?? [])
                .Where(charge => charge.InvoicedAmount > 0).Select(charge =>
                    new TaxFact(charge.TaxCode, charge.TaxRate, charge.InvoicedUntaxedAmount,
                        charge.InvoicedTaxAmount, charge.InvoicedAmount))), -1m, now, cancellationToken,value.OriginalDocumentId,value.ReturnedAt,localHour,
            officialDocumentTotal: -value.TotalAmount);

    private static async Task InsertTaxFactsAsync(
        SalesReportingSqlSession session,
        Guid documentId, string documentType, Guid tenantId, Guid businessId,
        DateOnly localDate, IEnumerable<TaxFact> lines, decimal sign,
        DateTimeOffset now, CancellationToken cancellationToken, Guid? originalSaleDocumentId = null,
        DateTimeOffset? occurredAt = null,byte? localHour=null,decimal? officialDocumentTotal=null)
    {
        const string sql = """
            INSERT reporting.SalesReportTaxFacts
              (SourceDocumentId,SourceDocumentType,OriginalSaleDocumentId,TaxCode,TaxRate,TenantId,BusinessId,
               BusinessLocalDate,TaxableAmount,TaxAmount,TotalAmount,ProjectedAt,OccurredAt,BusinessLocalHour,OfficialDocumentTotalAmount)
            SELECT @DocumentId,@DocumentType,@OriginalId,t.Code,t.Rate,@TenantId,@BusinessId,@LocalDate,
                   t.Taxable,t.Tax,t.Total,@ProjectedAt,@OccurredAt,@LocalHour,@OfficialDocumentTotal
            FROM OPENJSON(@Taxes) WITH
              (Code nvarchar(16),Rate decimal(9,6),Taxable decimal(19,4),
               Tax decimal(19,4),Total decimal(19,4)) t;
            """;
        var taxes = lines.GroupBy(x => new { x.Code, x.Rate }).Select(group => new
        {
            group.Key.Code, group.Key.Rate, Taxable = sign * group.Sum(x => x.Taxable),
            Tax = sign * group.Sum(x => x.Tax), Total = sign * group.Sum(x => x.Total)
        }).ToArray();
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@DocumentType", documentType);
        command.Parameters.AddWithValue("@OriginalId", originalSaleDocumentId ?? documentId);
        command.Parameters.AddWithValue("@OccurredAt", (object?)occurredAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@LocalHour",(object?)localHour??DBNull.Value);
        var official = command.Parameters.Add("@OfficialDocumentTotal", SqlDbType.Decimal);
        official.Precision = 19;
        official.Scale = 4;
        official.Value = (object?)officialDocumentTotal ?? DBNull.Value;
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@LocalDate", localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.Add("@Taxes", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(taxes);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != taxes.Length)
            throw new InvalidOperationException("No fue posible proyectar todos los impuestos del documento.");
    }

    private static async Task<OriginalSaleDimensions> ReadOriginalSaleDimensionsAsync(
        SalesReportingSqlSession session, Guid businessId,
        Guid documentId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT WarehouseId,WorkSessionId,SellerId,CustomerId,PartySiteId
            FROM reporting.SalesReportDocuments
            WHERE BusinessId=@BusinessId AND DocumentId=@DocumentId;
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("No fue posible proyectar la venta original.");
        return new OriginalSaleDimensions(reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4));
    }

    private async Task<DocumentCostProjection> InsertReturnLineFactsAsync(
        SalesReportingSqlSession session, SalesReturnDocumentPayload value,
        OriginalSaleDimensions original,
        DateOnly localDate, DateTimeOffset now, CancellationToken cancellationToken,byte localHour)
    {
        const string sql = """
            DECLARE @InsertedCosts TABLE(Cost decimal(19,4),Available bit);
            INSERT reporting.SalesReportLineFacts
            (
              FactId,TenantId,BusinessId,SourceDocumentId,SourceDocumentType,SourceLineNumber,
              OriginalSaleDocumentId,OriginalLineNumber,MovementType,OccurredAt,BusinessLocalDate,BusinessLocalHour,
              WarehouseId,WorkSessionId,SellerId,CustomerId,PartySiteId,ProductId,ProductCode,ProductName,
              CategoryId,CategoryName,SupplierId,SupplierName,Quantity,GrossAmount,DiscountAmount,UntaxedAmount,TaxAmount,
              TotalAmount,RecognizedCostAmount,ReturnReasonCode,ReturnReasonDescription,ReturnDisposition,
              WaiterPartyId,WaiterName,UnitCode,TaxCode,TaxRate,CompositionKind,CompositionDetailJson,CostAvailable,
              ProjectionVersion,ProjectedAt,CategoryHierarchyJson
            )
            OUTPUT inserted.RecognizedCostAmount,inserted.CostAvailable INTO @InsertedCosts
            SELECT batch.FactId,@TenantId,@BusinessId,@ReturnId,N'SalesReturn',batch.LineNumber,
                   @OriginalId,batch.OriginalLineNumber,N'Return',@OccurredAt,@LocalDate,@LocalHour,@WarehouseId,
                   @WorkSessionId,@SellerId,@CustomerId,@PartySiteId,original.ProductId,
                   original.ProductCode,original.ProductName,original.CategoryId,
                   original.CategoryName,original.SupplierId,original.SupplierName,
                   -batch.Quantity,-batch.Gross,-batch.Discount,-batch.Untaxed,-batch.Tax,
                   -batch.Total,CASE WHEN original.CostAvailable=1 THEN -batch.Cost ELSE 0 END,@Reason,@ReasonDescription,batch.InventoryDisposition,
                   original.WaiterPartyId,original.WaiterName,original.UnitCode,batch.TaxCode,batch.TaxRate,
                   original.CompositionKind,
                   (SELECT component.ProductId,component.ProductCode,component.ProductName,component.UnitCode,
                      CONVERT(decimal(19,6),-component.Quantity*batch.Quantity/NULLIF(original.Quantity,0)) Quantity,
                      CONVERT(decimal(19,4),-component.RecognizedCostAmount*batch.Quantity/NULLIF(original.Quantity,0)) RecognizedCostAmount
                    FROM OPENJSON(original.CompositionDetailJson) WITH(ProductId uniqueidentifier,ProductCode nvarchar(80),
                      ProductName nvarchar(300),UnitCode nvarchar(24),Quantity decimal(19,6),RecognizedCostAmount decimal(19,4)) component
                    FOR JSON PATH,INCLUDE_NULL_VALUES),
                   CASE WHEN batch.InventoryDisposition=N'ValueAdjustment' THEN 1 ELSE original.CostAvailable END,
                   @Version,@ProjectedAt,original.CategoryHierarchyJson
            FROM OPENJSON(@Lines) WITH(FactId uniqueidentifier,LineNumber int,OriginalLineNumber int,
              ProductId uniqueidentifier,Quantity decimal(19,6),Gross decimal(19,4),Discount decimal(19,4),
              Untaxed decimal(19,4),Tax decimal(19,4),Total decimal(19,4),Cost decimal(19,4),
              InventoryDisposition nvarchar(24),TaxCode nvarchar(16),TaxRate decimal(9,6)) batch
            JOIN reporting.SalesReportDocuments originalDocument ON originalDocument.DocumentId=@OriginalId AND originalDocument.BusinessId=@BusinessId
            JOIN reporting.SalesReportLineFacts original ON original.SourceDocumentId=@OriginalId
              AND original.SourceDocumentType=originalDocument.DocumentType AND original.SourceLineNumber=batch.OriginalLineNumber
              AND original.ProductId=batch.ProductId AND original.TenantId=@TenantId
            ;
            SELECT COUNT(*),COALESCE(-SUM(Cost),0),COALESCE(MIN(CONVERT(int,Available)),1),COUNT_BIG(CASE WHEN Available=0 THEN 1 END) FROM @InsertedCosts;
            """;
        var lines = value.Lines.OrderBy(line => line.LineNumber).Select(line => new
        {
            FactId = ids.NewId(), line.LineNumber, line.OriginalLineNumber, line.ProductId, line.Quantity,
            Gross = line.UntaxedAmount + line.DiscountAmount, Discount = line.DiscountAmount,
            Untaxed = line.UntaxedAmount, Tax = line.TaxAmount, Total = line.LineTotal,
            Cost = decimal.Round(line.Quantity * line.RecognizedUnitCost, 4, MidpointRounding.AwayFromZero),
            line.InventoryDisposition,line.TaxCode,line.TaxRate
        }).ToArray();
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.Add("@Lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(lines);
        command.Parameters.AddWithValue("@TenantId", value.TenantId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@ReturnId", value.ReturnId);
        command.Parameters.AddWithValue("@OriginalId", value.OriginalDocumentId);
        command.Parameters.AddWithValue("@OccurredAt", value.ReturnedAt);
        command.Parameters.AddWithValue("@LocalDate", localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@WarehouseId", value.WarehouseId);
        command.Parameters.AddWithValue("@WorkSessionId", (object?)(value.WorkSessionId ?? original.WorkSessionId) ?? DBNull.Value);
        command.Parameters.AddWithValue("@SellerId", (object?)original.SellerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@CustomerId", (object?)(value.CustomerId ?? original.CustomerId) ?? DBNull.Value);
        command.Parameters.AddWithValue("@PartySiteId", (object?)original.PartySiteId ?? DBNull.Value);
        command.Parameters.AddWithValue("@Reason", string.IsNullOrWhiteSpace(value.ReasonCode)
            ? value.CorrectionCode : value.ReasonCode);
        command.Parameters.AddWithValue("@ReasonDescription",value.ReasonDescription);
        command.Parameters.AddWithValue("@Version", ProjectionVersion);
        command.Parameters.AddWithValue("@LocalHour", localHour);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        await using var inserted=await command.ExecuteReaderAsync(cancellationToken);
        if(!await inserted.ReadAsync(cancellationToken)||inserted.GetInt32(0)!=lines.Length)
            throw new InvalidOperationException("No fue posible proyectar todas las partidas de la devolución.");
        return new(inserted.GetDecimal(1),inserted.GetInt32(2)==1,inserted.GetInt64(3));
    }

    private static async Task UpdateReturnedDocumentAsync(
        SalesReportingSqlSession session, SalesReturnDocumentPayload value,
        decimal returnedCost, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE reporting.SalesReportDocuments
            SET ReturnedUntaxedAmount=ReturnedUntaxedAmount+@Untaxed,
                ReturnedTaxAmount=ReturnedTaxAmount+@Tax,
                ReturnedTotalAmount=ReturnedTotalAmount+@Total,
                ReturnedCostAmount=ReturnedCostAmount+@Cost,
                ProjectedAt=@ProjectedAt
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", value.OriginalDocumentId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        AddDecimal(command, "@Untaxed", value.UntaxedAmount, 19, 4);
        AddDecimal(command, "@Tax", value.TaxAmount, 19, 4);
        AddDecimal(command, "@Total", value.TotalAmount, 19, 4);
        AddDecimal(command, "@Cost", returnedCost, 19, 4);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("La venta original aún no está en la proyección de ventas.");
    }

    private static async Task InsertReturnPaymentFactAsync(
        SalesReportingSqlSession session, SalesReturnDocumentPayload value,
        DateOnly localDate, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var appliedAmount = value.EconomicResolution == ReturnEconomicResolutions.CustomerCredit
            ? value.SettlementAmount ?? value.TotalAmount : value.ReceivableReversalAmount ?? 0;
        const string sql = """
            INSERT reporting.SalesReportPaymentFacts
              (SourceDocumentId,SourceDocumentType,PaymentNumber,TenantId,BusinessId,
               BusinessLocalDate,MovementType,MethodCode,Amount,Reference,WorkSessionId,ProjectedAt)
            SELECT @DocumentId,N'SalesReturn',payment.Number,@TenantId,@BusinessId,@LocalDate,
                   payment.Movement,payment.Method,-payment.Amount,@Reference,@WorkSessionId,@ProjectedAt
            FROM (VALUES(1,N'Refund',@Method,@RefundAmount),
                        (CASE WHEN @RefundAmount>0 THEN 2 ELSE 1 END,N'CreditApplication',N'CustomerCredit',@CreditAmount))
              payment(Number,Movement,Method,Amount)
            WHERE payment.Amount>0;
            """;
        if (appliedAmount == 0 && value.RefundAmount == 0) return;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", value.ReturnId);
        command.Parameters.AddWithValue("@TenantId", value.TenantId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@LocalDate", localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@Reference", value.DocumentNumber);
        command.Parameters.AddWithValue("@WorkSessionId", (object?)value.WorkSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@ProjectedAt", now);
        command.Parameters.AddWithValue("@Method", (object?)value.RefundMethodCode ?? DBNull.Value);
        command.Parameters.AddWithValue("@RefundAmount", value.RefundAmount);
        command.Parameters.AddWithValue("@CreditAmount", appliedAmount);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string DimensionDeltasSql(string sourceDocumentsSql) => $"""
            ;WITH sourceDocuments AS({sourceDocumentsSql}), lineDimensions AS
            (
              SELECT f.SourceDocumentId,f.BusinessLocalDate,v.DimensionType,v.DimensionKey,MAX(v.DimensionLabel) DimensionLabel,
                     @DocumentCount DocumentCount,SUM(CASE WHEN f.ItemKind=N'Product' THEN f.Quantity ELSE 0 END) Quantity,
                     SUM(CASE WHEN f.MovementType=N'Sale' THEN f.GrossAmount ELSE 0 END) GrossSales,
                     SUM(CASE WHEN f.MovementType=N'Sale' THEN f.DiscountAmount ELSE 0 END) Discounts,
                     -SUM(CASE WHEN f.MovementType=N'Return' THEN f.UntaxedAmount ELSE 0 END) Returns,
                     SUM(f.UntaxedAmount) NetUntaxed,SUM(f.TaxAmount) NetTax,
                     SUM(f.TotalAmount)+CASE WHEN v.DimensionType IN(N'Customer',N'Seller',N'Warehouse') THEN COALESCE(MAX(m.RoundingAdjustmentAmount),0) ELSE 0 END NetTotal,
                     CASE WHEN COUNT_BIG(*)=COUNT_BIG(f.RecognizedCostAmount) THEN SUM(f.RecognizedCostAmount) END NetCost,
                     CASE WHEN COUNT_BIG(*)=COUNT_BIG(f.RecognizedCostAmount) THEN SUM(f.UntaxedAmount-f.RecognizedCostAmount) END GrossProfit
              FROM reporting.SalesReportActivity(@TenantId,@BusinessId,@LocalDate,@ThroughDate,@SourceDocumentId,NULL,0) f
              INNER JOIN sourceDocuments selected ON selected.SourceDocumentId=f.SourceDocumentId
              LEFT JOIN reporting.SalesReportDocumentMovements(@TenantId,@BusinessId,@LocalDate,@ThroughDate) m
                ON m.SourceDocumentId=f.SourceDocumentId AND m.SourceDocumentType=f.SourceDocumentType
              INNER JOIN reporting.SalesReportDocuments d ON d.DocumentId=f.OriginalSaleDocumentId
              CROSS APPLY(VALUES
                (N'Customer',COALESCE(CONVERT(nvarchar(80),d.CustomerId),N'final-consumer'),d.CustomerName),
                (N'Seller',COALESCE(CONVERT(nvarchar(80),d.SellerId),N'no-seller'),d.SellerName),
                (N'Supplier',COALESCE(CONVERT(nvarchar(80),f.SupplierId),N'no-supplier'),COALESCE(f.SupplierName,N'Sin proveedor asociado')),
                (N'Product',COALESCE(CONVERT(nvarchar(80),f.ProductId),N'no-product'),CASE WHEN f.ProductId IS NULL THEN N'Servicios y cargos sin producto' ELSE f.ItemName END),
                (N'Category',COALESCE(CONVERT(nvarchar(80),f.CategoryId),N'no-category'),COALESCE(f.CategoryName,N'Sin categoría')),
                (N'Warehouse',COALESCE(CONVERT(nvarchar(80),d.WarehouseId),N'no-warehouse'),COALESCE(d.WarehouseName,N'Sin bodega'))
              ) v(DimensionType,DimensionKey,DimensionLabel)
              WHERE f.BusinessId=@BusinessId AND (@SourceDocumentId IS NULL OR f.SourceDocumentId=@SourceDocumentId)
                AND f.SourceDocumentType=@SourceDocumentType
              GROUP BY f.SourceDocumentId,f.BusinessLocalDate,v.DimensionType,v.DimensionKey
            )
            ,dimensionDeltas AS(
              SELECT BusinessLocalDate,DimensionType,DimensionKey,MAX(DimensionLabel) DimensionLabel,
                SUM(DocumentCount) DocumentCount,SUM(Quantity) Quantity,SUM(GrossSales) GrossSales,
                SUM(Discounts) Discounts,SUM(Returns) Returns,SUM(NetUntaxed) NetUntaxed,
                SUM(NetTax) NetTax,SUM(NetTotal) NetTotal,
                CASE WHEN COUNT_BIG(*)=COUNT_BIG(NetCost) THEN SUM(NetCost) END NetCost,
                CASE WHEN COUNT_BIG(*)=COUNT_BIG(GrossProfit) THEN SUM(GrossProfit) END GrossProfit
              FROM lineDimensions GROUP BY BusinessLocalDate,DimensionType,DimensionKey)
            MERGE reporting.SalesReportDailyDimensionTotals WITH(HOLDLOCK) AS target
            USING dimensionDeltas source
            ON target.BusinessId=@BusinessId AND target.BusinessLocalDate=source.BusinessLocalDate
              AND target.DimensionType=source.DimensionType AND target.DimensionKey=source.DimensionKey
              AND target.CurrencyCode=N'COP'
            WHEN MATCHED THEN UPDATE SET DimensionLabel=source.DimensionLabel,
              DocumentCount=target.DocumentCount+source.DocumentCount,
              Quantity=target.Quantity+source.Quantity,GrossSales=target.GrossSales+source.GrossSales,
              Discounts=target.Discounts+source.Discounts,Returns=target.Returns+source.Returns,
              NetUntaxedSales=target.NetUntaxedSales+source.NetUntaxed,
              NetTax=target.NetTax+source.NetTax,NetTotalSales=target.NetTotalSales+source.NetTotal,
              NetRecognizedCost=target.NetRecognizedCost+source.NetCost,
              GrossProfit=target.GrossProfit+source.GrossProfit,ProjectionVersion=@Version,UpdatedAt=@Now
            WHEN NOT MATCHED THEN INSERT
              (BusinessId,BusinessLocalDate,DimensionType,DimensionKey,DimensionLabel,CurrencyCode,
               DocumentCount,Quantity,GrossSales,Discounts,Returns,NetUntaxedSales,NetTax,
               NetTotalSales,NetRecognizedCost,GrossProfit,ProjectionVersion,UpdatedAt)
            VALUES(@BusinessId,source.BusinessLocalDate,source.DimensionType,source.DimensionKey,
              source.DimensionLabel,N'COP',source.DocumentCount,source.Quantity,source.GrossSales,
              source.Discounts,source.Returns,source.NetUntaxed,source.NetTax,source.NetTotal,
              source.NetCost,source.GrossProfit,@Version,@Now);
        """;

    private static async Task ApplyDimensionDeltasAsync(
        SalesReportingSqlSession session, Guid businessId, Guid sourceDocumentId,
        string sourceDocumentType, long documentCount, DateTimeOffset now,
        CancellationToken cancellationToken,
        Guid tenantId,DateOnly localDate)
    {
        var sql = DimensionDeltasSql("SELECT @SourceDocumentId SourceDocumentId");
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@SourceDocumentId", sourceDocumentId);
        command.Parameters.AddWithValue("@SourceDocumentType", sourceDocumentType);
        command.Parameters.AddWithValue("@DocumentCount", documentCount);
        command.Parameters.AddWithValue("@TenantId",tenantId);
        command.Parameters.AddWithValue("@LocalDate",localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@ThroughDate",localDate.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@Version", ProjectionVersion);
        command.Parameters.AddWithValue("@Now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string DailyDeltaMergeSql = """
            MERGE reporting.SalesReportDailyTotals WITH(HOLDLOCK) AS target
            USING (SELECT BusinessId,BusinessLocalDate,CurrencyCode,SUM(DocumentCount) DocumentCount,SUM(UnitsSold) UnitsSold,
              SUM(UnitsReturned) UnitsReturned,SUM(GrossSales) GrossSales,SUM(Discounts) Discounts,SUM(Returns) Returns,
              SUM(NetUntaxedSales) NetUntaxedSales,SUM(NetTax) NetTax,SUM(NetTotalSales) NetTotalSales,
              SUM(NetRecognizedCost) NetRecognizedCost,SUM(GrossProfit) GrossProfit,SUM(CreditSales) CreditSales,
              SUM(Collected) Collected,SUM(Refunded) Refunded,SUM(UnknownCostDocumentCount) UnknownCostDocumentCount
              FROM #DailyDeltas GROUP BY BusinessId,BusinessLocalDate,CurrencyCode) source
            ON target.BusinessId=source.BusinessId
               AND target.BusinessLocalDate=source.BusinessLocalDate
               AND target.CurrencyCode=source.CurrencyCode
            WHEN MATCHED THEN UPDATE SET
              DocumentCount=target.DocumentCount+source.DocumentCount,
              UnitsSold=target.UnitsSold+source.UnitsSold,
              UnitsReturned=target.UnitsReturned+source.UnitsReturned,
              GrossSales=target.GrossSales+source.GrossSales,
              Discounts=target.Discounts+source.Discounts,
              Returns=target.Returns+source.Returns,
              NetUntaxedSales=target.NetUntaxedSales+source.NetUntaxedSales,
              NetTax=target.NetTax+source.NetTax,
              NetTotalSales=target.NetTotalSales+source.NetTotalSales,
              NetRecognizedCost=target.NetRecognizedCost+source.NetRecognizedCost,
              GrossProfit=target.GrossProfit+source.GrossProfit,
              UnknownCostDocumentCount=target.UnknownCostDocumentCount+source.UnknownCostDocumentCount,
              CreditSales=target.CreditSales+source.CreditSales,
              Collected=target.Collected+source.Collected,
              Refunded=target.Refunded+source.Refunded,
              ProjectionVersion=@Version,UpdatedAt=@Now
            WHEN NOT MATCHED THEN INSERT
              (BusinessId,BusinessLocalDate,CurrencyCode,DocumentCount,UnitsSold,UnitsReturned,
               GrossSales,Discounts,Returns,NetUntaxedSales,NetTax,NetTotalSales,
               NetRecognizedCost,GrossProfit,CreditSales,Collected,Refunded,ProjectionVersion,UpdatedAt,UnknownCostDocumentCount)
            VALUES
              (source.BusinessId,source.BusinessLocalDate,source.CurrencyCode,source.DocumentCount,source.UnitsSold,source.UnitsReturned,
               source.GrossSales,source.Discounts,source.Returns,source.NetUntaxedSales,source.NetTax,source.NetTotalSales,
               source.NetRecognizedCost,source.GrossProfit,source.CreditSales,source.Collected,source.Refunded,@Version,@Now,source.UnknownCostDocumentCount);
        """;

    private static async Task ApplyDailyDeltaAsync(
        SalesReportingSqlSession session, Guid businessId, DateOnly date,
        long documentCount, decimal unitsSold, decimal unitsReturned, decimal grossSales,
        decimal discounts, decimal returns, decimal netUntaxed, decimal netTax, decimal netTotal,
        decimal netCost, decimal grossProfit, decimal creditSales, decimal collected,
        decimal refunded, DateTimeOffset now, CancellationToken cancellationToken,
        long unknownCostDocumentCount = 0)
    {
        var sql = """
            SELECT
              @BusinessId BusinessId,
              @Date BusinessLocalDate,
              @Currency CurrencyCode,
              @DocumentCount DocumentCount,
              @UnitsSold UnitsSold,
              @UnitsReturned UnitsReturned,
              @GrossSales GrossSales,
              @Discounts Discounts,
              @Returns Returns,
              @NetUntaxed NetUntaxedSales,
              @NetTax NetTax,
              @NetTotal NetTotalSales,
              @NetCost NetRecognizedCost,
              @GrossProfit GrossProfit,
              @CreditSales CreditSales,
              @Collected Collected,
              @Refunded Refunded,
              @UnknownCost UnknownCostDocumentCount
            INTO #DailyDeltas;
            """ + DailyDeltaMergeSql;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@Date", date.ToDateTime(TimeOnly.MinValue));
        command.Parameters.AddWithValue("@Currency", "COP");
        command.Parameters.AddWithValue("@DocumentCount", documentCount);
        AddDecimal(command, "@UnitsSold", unitsSold, 19, 6);
        AddDecimal(command, "@UnitsReturned", unitsReturned, 19, 6);
        AddDecimal(command, "@GrossSales", grossSales, 19, 4);
        AddDecimal(command, "@Discounts", discounts, 19, 4);
        AddDecimal(command, "@Returns", returns, 19, 4);
        AddDecimal(command, "@NetUntaxed", netUntaxed, 19, 4);
        AddDecimal(command, "@NetTax", netTax, 19, 4);
        AddDecimal(command, "@NetTotal", netTotal, 19, 4);
        AddDecimal(command, "@NetCost", netCost, 19, 4);
        AddDecimal(command, "@GrossProfit", grossProfit, 19, 4);
        AddDecimal(command, "@CreditSales", creditSales, 19, 4);
        AddDecimal(command, "@Collected", collected, 19, 4);
        AddDecimal(command, "@Refunded", refunded, 19, 4);
        command.Parameters.AddWithValue("@UnknownCost", unknownCostDocumentCount);
        command.Parameters.AddWithValue("@Version", ProjectionVersion);
        command.Parameters.AddWithValue("@Now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateCheckpointAsync(
        SalesReportingSqlSession session, Guid businessId,
        Guid documentId, string documentType, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        const string sql = """
            MERGE reporting.SalesReportingCheckpoints WITH(HOLDLOCK) AS target
            USING (SELECT @BusinessId BusinessId,@Version ProjectionVersion) source
            ON target.BusinessId=source.BusinessId AND target.ProjectionVersion=source.ProjectionVersion
            WHEN MATCHED THEN UPDATE SET LastSourceDocumentId=@DocumentId,
              LastSourceDocumentType=@DocumentType,LastProjectedAt=@Now,LastError=NULL
            WHEN NOT MATCHED THEN INSERT
              (BusinessId,ProjectionVersion,LastSourceDocumentId,LastSourceDocumentType,LastProjectedAt,LastError)
            VALUES(@BusinessId,@Version,@DocumentId,@DocumentType,@Now,NULL);
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@Version", ProjectionVersion);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@DocumentType", documentType);
        command.Parameters.AddWithValue("@Now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RefreshProductRotationAsync(
        SalesReportingSqlSession session, Guid businessId, Guid sourceDocumentId,
        string sourceDocumentType, DateOnly windowEndDate, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "reporting.ProductRotationRefresh", session.Connection, session.Transaction)
        {
            CommandType = CommandType.StoredProcedure
        };
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@SourceDocumentId", sourceDocumentId);
        command.Parameters.AddWithValue("@SourceDocumentType", sourceDocumentType);
        command.Parameters.Add("@EndDate", SqlDbType.Date).Value = windowEndDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.AddWithValue("@ProjectionVersion", ProjectionVersion);
        command.Parameters.AddWithValue("@Now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddDecimal(
        SqlCommand command, string name, decimal value, byte precision, byte scale)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = precision;
        parameter.Scale = scale;
        parameter.Value = value;
    }

    private static void AddNullableDecimal(
        SqlCommand command,string name,decimal? value,byte precision,byte scale)
    {
        var parameter=command.Parameters.Add(name,SqlDbType.Decimal);
        parameter.Precision=precision;parameter.Scale=scale;
        parameter.Value=(object?)value??DBNull.Value;
    }

    private sealed record TaxFact(
        string Code, decimal Rate, decimal Taxable, decimal Tax, decimal Total);

    private sealed record OriginalSaleDimensions(
        Guid WarehouseId, Guid? WorkSessionId, Guid? SellerId, Guid? CustomerId, Guid? PartySiteId);
}
