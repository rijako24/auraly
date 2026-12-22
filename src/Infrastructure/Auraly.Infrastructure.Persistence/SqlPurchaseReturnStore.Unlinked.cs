using System.Data;
using System.Text.Json;
using Auraly.Application.Purchasing;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Purchasing;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlPurchaseReturnStore
{
    public async Task<PurchaseReturnFormOptions> GetFormOptionsAsync(PurchasingUserIdentity user, CancellationToken token)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("""
            SELECT account.AccountId,account.Code,account.Name FROM dbo.Businesses business
            CROSS APPLY accounting.ConfiguredPostingAccount(@Tenant,@Business,@Category,@On) setup
            JOIN dbo.AccountingAccounts account ON account.AccountId=setup.AccountId AND account.TenantId=@Tenant
            WHERE business.BusinessId=@Business AND business.TenantId=@Tenant AND business.IsActive=1;
            SELECT warehouse.WarehouseId,warehouse.Code,warehouse.Name FROM dbo.Warehouses warehouse
            JOIN dbo.Businesses business ON business.BusinessId=warehouse.BusinessId AND business.TenantId=@Tenant AND business.IsActive=1
            WHERE warehouse.BusinessId=@Business AND warehouse.IsActive=1 AND warehouse.IsSystem=0 AND warehouse.UseForGoodsReceipts=1
            ORDER BY warehouse.Name,warehouse.WarehouseId;
            """, connection);
        command.Parameters.AddWithValue("@Tenant", user.TenantId);
        command.Parameters.AddWithValue("@Business", user.BusinessId);
        command.Parameters.AddWithValue("@Category", AccountingCategories.SupplierCreditsReceivable);
        command.Parameters.Add("@On", SqlDbType.Date).Value = timeProvider.GetUtcNow().UtcDateTime.Date;
        await using var reader = await command.ExecuteReaderAsync(token);
        var account = await reader.ReadAsync(token) ? new PurchaseReturnAccount(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)) : null;
        await reader.NextResultAsync(token);
        var warehouses = new List<GoodsReceiptWarehouseOption>();
        while (await reader.ReadAsync(token)) warehouses.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2)));
        return new(account, warehouses);
    }

    private static async Task<OriginalReceipt> ValidateUnlinkedAsync(SqlConnection connection, SqlTransaction transaction,
        PurchasingUserIdentity user, PurchaseReturnUnlinked value, DateTimeOffset at, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            SELECT 1 FROM dbo.Businesses business
            JOIN dbo.Warehouses warehouse ON warehouse.BusinessId=business.BusinessId AND warehouse.WarehouseId=@Warehouse
              AND warehouse.UseForGoodsReceipts=1 AND warehouse.IsActive=1 AND warehouse.IsSystem=0
            JOIN dbo.Suppliers supplier ON supplier.SupplierId=@Supplier AND supplier.TenantId=business.TenantId AND supplier.IsActive=1
            JOIN dbo.Parties party ON party.PartyId=supplier.PartyId AND party.TenantId=@Tenant AND party.IsActive=1
            JOIN dbo.PartySites site ON site.PartyId=party.PartyId AND site.PartySiteId=@Site AND site.IsActive=1
            JOIN dbo.AccountingCostCenters center ON center.CostCenterId=@Center AND center.TenantId=@Tenant AND center.IsActive=1
            WHERE business.TenantId=@Tenant AND business.BusinessId=@Business AND business.IsActive=1;
            """, connection, transaction);
        command.Parameters.AddWithValue("@Business", user.BusinessId);
        command.Parameters.AddWithValue("@Tenant", user.TenantId);
        command.Parameters.AddWithValue("@Supplier", value.SupplierId);
        command.Parameters.AddWithValue("@Site", value.PartySiteId);
        command.Parameters.AddWithValue("@Warehouse", value.WarehouseId);
        command.Parameters.AddWithValue("@Center", value.CostCenterId);
        if (await command.ExecuteScalarAsync(token) is null)
            throw new PurchasingValidationException("Selecciona proveedor, sede del proveedor, bodega de compras y centro de costo activos.");
        return new(value.WarehouseId, value.SupplierId, at, "COP", null, null, null);
    }

    private static async Task<IReadOnlyList<PurchaseReturnLineSnapshot>> LoadUnlinkedLinesAsync(SqlConnection connection,
        SqlTransaction transaction, PurchasingUserIdentity user, PurchaseReturnUnlinked value, Guid? previous,
        CancellationToken token)
    {
        await using var command = new SqlCommand("""
            WITH requested AS (
              SELECT CONVERT(int,number.[key])+1 LineNumber,input.ProductId,input.Quantity,input.UnitValue,
                product.Name,stock.ProductId StockProductId,
                TRY_CONVERT(decimal(19,6),input.Quantity*COALESCE(link.InventoryFactor,1)) BaseQuantity
              FROM OPENJSON(@Lines) number
              CROSS APPLY OPENJSON(number.value) WITH(ProductId uniqueidentifier,Quantity decimal(19,6),UnitValue decimal(19,6)) input
              LEFT JOIN dbo.Products product ON product.ProductId=input.ProductId AND product.TenantId=@Tenant AND product.IsActive=1
              LEFT JOIN dbo.ProductLinks link ON link.ChildProductId=product.ProductId AND link.TenantId=@Tenant AND link.IsActive=1 AND link.SharesInventory=1
              LEFT JOIN dbo.Products stock ON stock.ProductId=COALESCE(link.ParentProductId,product.ProductId)
                AND stock.TenantId=@Tenant AND stock.ManageStock=1 AND stock.IsActive=1
            ), required AS (
              SELECT StockProductId,SUM(BaseQuantity) Quantity FROM requested GROUP BY StockProductId
            )
            SELECT requested.LineNumber,requested.ProductId,requested.Name,requested.Quantity,requested.UnitValue,
              CONVERT(bit,CASE WHEN requested.BaseQuantity>0
                AND required.Quantity<=COALESCE(balance.QuantityOnHand,0)+COALESCE(rewind.Quantity,0) THEN 1 ELSE 0 END)
            FROM requested LEFT JOIN required ON required.StockProductId=requested.StockProductId
            LEFT JOIN dbo.InventoryBalances balance ON balance.BusinessId=@Business AND balance.WarehouseId=@Warehouse
              AND balance.ProductId=required.StockProductId
            OUTER APPLY (SELECT SUM(-movement.QuantityChange) Quantity FROM dbo.InventoryMovements movement
              WHERE movement.DocumentId=@Previous AND movement.DocumentType=N'PurchaseReturn' AND movement.MovementType=N'PurchaseReturn'
                AND movement.BusinessId=@Business AND movement.WarehouseId=@Warehouse AND movement.ProductId=required.StockProductId) rewind
            ORDER BY requested.LineNumber;
            """, connection, transaction);
        command.Parameters.AddWithValue("@Business", user.BusinessId);
        command.Parameters.AddWithValue("@Tenant", user.TenantId);
        command.Parameters.AddWithValue("@Warehouse", value.WarehouseId);
        command.Parameters.Add("@Previous", SqlDbType.UniqueIdentifier).Value = (object?)previous ?? DBNull.Value;
        command.Parameters.Add("@Lines", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(value.Lines);
        var lines = new List<PurchaseReturnLineSnapshot>(value.Lines.Count);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            if (reader.IsDBNull(2) || !reader.GetBoolean(5))
                throw new PurchasingConflictException("Solo puedes devolver productos inventariables con existencias suficientes en la bodega seleccionada.");
            var quantity = reader.GetDecimal(3);
            var unitValue = reader.GetDecimal(4);
            var amount = decimal.Round(quantity * unitValue, 4, MidpointRounding.AwayFromZero);
            if (amount is <= 0 or >= 1_000_000_000_000_000m)
                throw new PurchasingValidationException("El valor reconocido por renglón está fuera del rango permitido.");
            lines.Add(new(reader.GetInt32(0), 0, reader.GetGuid(1), reader.GetString(2), quantity, unitValue, 0,
                "", 0, PurchasingTaxTreatments.NotApplicable, amount, 0, amount, 0));
        }
        if (lines.Count != value.Lines.Count || lines.Sum(line => line.LineTotal) >= 1_000_000_000_000_000m)
            throw new PurchasingValidationException("El detalle de la devolución o su valor total no es válido.");
        return lines;
    }
}
