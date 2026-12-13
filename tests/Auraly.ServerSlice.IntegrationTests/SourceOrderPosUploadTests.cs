using System.Net;
using System.Net.Http.Json;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class SourceOrderPosUploadTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Accepted_sale_is_processed_even_when_another_work_session_is_open()
    {
        var originalWorkSessionId = Guid.NewGuid();
        await using (var seedConnection = new SqlConnection(fixture.ConnectionString))
        {
            await seedConnection.OpenAsync();
            await using var seed = seedConnection.CreateCommand();
            seed.CommandText = """
                INSERT dbo.WorkSessions(
                  WorkSessionId,TenantId,BusinessId,WarehouseId,UserId,DeviceId,
                  OpenedAt,LastActivityAt,ClosedAt,Status)
                VALUES(
                  @WorkSessionId,@TenantId,@BusinessId,@WarehouseId,@UserId,@DeviceId,
                  DATEADD(hour,-2,SYSDATETIMEOFFSET()),
                  DATEADD(hour,-1,SYSDATETIMEOFFSET()),
                  DATEADD(hour,-1,SYSDATETIMEOFFSET()),N'Closed');
                """;
            seed.Parameters.AddWithValue("@WorkSessionId", originalWorkSessionId);
            seed.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            seed.Parameters.AddWithValue("@UserId", fixture.UserId);
            seed.Parameters.AddWithValue("@DeviceId", fixture.DeviceId);
            await seed.ExecuteNonQueryAsync();
        }
        var request = fixture.CreateValidRequest(8_899) with
        {
            WorkSessionId = originalWorkSessionId,
            DocumentId = Guid.NewGuid()
        };
        using var client = fixture.CreateClient();
        using var upload = fixture.CreateUploadMessage(request);
        using var response = await client.SendAsync(upload);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var verify = connection.CreateCommand();
        verify.CommandText = """
            SELECT d.ProcessingStatus,j.Status,ws.Status,
                   COUNT(DISTINCT reportJob.SalesReportingJobId),
                   COUNT(DISTINCT movement.WorkSessionMovementId),
                   MAX(posting.Status)
            FROM dbo.SalesDocuments d
            INNER JOIN dbo.DocumentProcessingJobs j ON j.DocumentId=d.DocumentId
            INNER JOIN dbo.WorkSessions ws ON ws.WorkSessionId=d.WorkSessionId
            LEFT JOIN reporting.SalesReportingJobs reportJob
              ON reportJob.SourceDocumentId=d.DocumentId
            LEFT JOIN dbo.WorkSessionMovements movement
              ON movement.DocumentId=d.DocumentId AND movement.WorkSessionId=d.WorkSessionId
            LEFT JOIN dbo.AccountingPostingJobs posting
              ON posting.SourceDocumentId=d.DocumentId
            WHERE d.DocumentId=@DocumentId
            GROUP BY d.ProcessingStatus,j.Status,ws.Status;
            """;
        verify.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Completed", reader.GetString(0));
        Assert.Equal("Completed", reader.GetString(1));
        Assert.Equal("Closed", reader.GetString(2));
        Assert.Equal(1, reader.GetInt32(3));
        Assert.Equal(request.Payments.Count, reader.GetInt32(4));
        Assert.Equal("Posted", reader.GetString(5));
    }

    [Fact]
    public async Task Invoice_and_receipt_without_source_order_process_without_order_side_effects()
    {
        var receiptSeriesId = Guid.NewGuid();
        var receiptSeriesCode = $"T{receiptSeriesId:N}"[..4].ToUpperInvariant();
        var productId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT dbo.DocumentSeries(
                  DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,
                  SeriesCode,Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
                VALUES(
                  @SeriesId,@BusinessId,@DeviceId,N'SalesReceipt',N'CVI',
                  @SeriesCode,8,1,99999999,1,1,SYSDATETIMEOFFSET());

                INSERT dbo.Products(
                  ProductId,TenantId,Source,Sku,Name,Currency,
                  ManageStock,IsActive,CreatedAt)
                VALUES(
                  @ProductId,@TenantId,0,@Sku,N'Producto documentos sin pedido',N'COP',
                  1,1,SYSUTCDATETIME());

                INSERT dbo.InventoryBalances(
                  BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,
                  InventoryValue,LastProcessingSequence,UpdatedAt)
                VALUES(@BusinessId,@WarehouseId,@ProductId,10,5000,50000,1,SYSDATETIMEOFFSET());

                """;
            seed.Parameters.AddWithValue("@SeriesId", receiptSeriesId);
            seed.Parameters.AddWithValue("@SeriesCode", receiptSeriesCode);
            seed.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@DeviceId", fixture.DeviceId);
            seed.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            seed.Parameters.AddWithValue("@ProductId", productId);
            seed.Parameters.AddWithValue("@Sku", $"NO-ORDER-{productId:N}");
            await seed.ExecuteNonQueryAsync();
        }

        var invoiceBase = fixture.CreateValidRequest(182);
        var invoice = invoiceBase with
        {
            Lines = invoiceBase.Lines
                .Select(line => line with { ProductId = productId })
                .ToArray(),
        };
        var receiptBase = fixture.CreateValidRequest(183);
        var receipt = receiptBase with
        {
            DocumentNumber = new PosSaleDocumentNumberContract(
                receiptSeriesId,
                PosSaleDocumentTypes.Receipt,
                "CVI",
                receiptSeriesCode,
                183,
                8,
                $"CVI{receiptSeriesCode}-00000183"),
            CommercialSnapshot = receiptBase.CommercialSnapshot with
            {
                DocumentType = PosSaleDocumentTypes.Receipt,
            },
            FiscalSnapshot = null,
            UblSnapshot = null,
            SourceOrderId = null,
            Lines = receiptBase.Lines
                .Select(line => line with { ProductId = productId })
                .ToArray(),
        };

        using var client = fixture.CreateClient();
        using (var upload = fixture.CreateUploadMessage(invoice))
        using (var response = await client.SendAsync(upload))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<PosSaleUploadResponse>();
            Assert.NotNull(result);
            Assert.Equal(PosSaleRemoteStatuses.FiscalVerified, result.Status);
        }

        using (var upload = fixture.CreateUploadMessage(receipt))
        using (var response = await client.SendAsync(upload))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<PosSaleUploadResponse>();
            Assert.NotNull(result);
            Assert.Equal(PosSaleRemoteStatuses.CommercialAccepted, result.Status);
        }
        await AssertProcessingCompletedAsync(invoice.DocumentId);
        await AssertProcessingCompletedAsync(receipt.DocumentId);

        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM dbo.SalesDocuments
               WHERE DocumentId IN (@InvoiceId,@ReceiptId) AND ProcessingStatus=N'Completed'),
              (SELECT COUNT(*) FROM dbo.SalesDocuments
               WHERE DocumentId=@InvoiceId AND DocumentType=N'SalesInvoice'),
              (SELECT COUNT(*) FROM dbo.SalesDocuments
               WHERE DocumentId=@ReceiptId AND DocumentType=N'SalesReceipt'),
              (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks
               WHERE DocumentId IN (@InvoiceId,@ReceiptId)),
              (SELECT COUNT(*) FROM dbo.InventoryMovements
               WHERE DocumentId IN (@InvoiceId,@ReceiptId) AND MovementType=N'Sale'
                 AND WarehouseId=@SalesWarehouseId),
              (SELECT COUNT(*) FROM dbo.InventoryMovements
               WHERE DocumentId IN (@InvoiceId,@ReceiptId)
                 AND MovementType IN (N'TransferOut',N'TransferIn'));
            """;
        verify.Parameters.AddWithValue("@InvoiceId", invoice.DocumentId);
        verify.Parameters.AddWithValue("@ReceiptId", receipt.DocumentId);
        verify.Parameters.AddWithValue("@SalesWarehouseId", fixture.WarehouseId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(2, reader.GetInt32(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(1, reader.GetInt32(2));
        Assert.Equal(0, reader.GetInt32(3));
        Assert.Equal(2, reader.GetInt32(4));
        Assert.Equal(0, reader.GetInt32(5));

        using var returns = fixture.CreateAdminClient(SalesReturnPermissionCodes.Read);
        using var returnableResponse = await returns.GetAsync(
            $"/api/commerce/v1/sales-returns/sales?page=1&pageSize=20&search={Uri.EscapeDataString(receipt.DocumentNumber.FullNumber)}&withAvailableQuantity=true");
        Assert.True(returnableResponse.IsSuccessStatusCode,
            await returnableResponse.Content.ReadAsStringAsync());
        var returnable = await returnableResponse.Content.ReadFromJsonAsync<ReturnableSalePage>();
        var receiptResult = Assert.Single(returnable!.Items,
            item => item.DocumentId == receipt.DocumentId);
        Assert.Equal(string.Empty, receiptResult.FiscalNumber);
        Assert.Equal(string.Empty, receiptResult.Cufe);
    }

    [Fact]
    public async Task Receipt_with_an_unassigned_series_is_reported_as_a_conflict()
    {
        var requestBase = fixture.CreateValidRequest(1_984);
        var seriesId = Guid.NewGuid();
        var seriesCode = $"X{seriesId:N}"[..4].ToUpperInvariant();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT dbo.DocumentSeries(
                  DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,
                  SeriesCode,Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
                VALUES(
                  @SeriesId,@BusinessId,@OtherDeviceId,N'SalesReceipt',N'CVI',
                  @SeriesCode,8,1,99999999,1,1,SYSDATETIMEOFFSET());
                """;
            seed.Parameters.AddWithValue("@SeriesId", seriesId);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@OtherDeviceId", fixture.DeniedDeviceId);
            seed.Parameters.AddWithValue("@SeriesCode", seriesCode);
            await seed.ExecuteNonQueryAsync();
        }
        var request = requestBase with
        {
            DocumentNumber = new PosSaleDocumentNumberContract(
                seriesId, PosSaleDocumentTypes.Receipt, "CVI", seriesCode,
                1_984, 8, $"CVI{seriesCode}-00001984"),
            CommercialSnapshot = requestBase.CommercialSnapshot with
            {
                DocumentType = PosSaleDocumentTypes.Receipt,
            },
            FiscalSnapshot = null,
            UblSnapshot = null,
        };

        using var client = fixture.CreateClient();
        using var upload = fixture.CreateUploadMessage(request);
        using var response = await client.SendAsync(upload);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<PosSaleUploadResponse>();
        Assert.NotNull(result);
        Assert.Equal(PosSaleRemoteStatuses.FiscalIntegrityConflict, result.Status);
    }

    [Theory]
    [InlineData(SaleCollectionMode.Dispatch, false)]
    [InlineData(SaleCollectionMode.Session, false)]
    [InlineData(SaleCollectionMode.Session, true)]
    public async Task Pos_sale_uses_the_warehouse_for_the_order_checkout_origin(SaleCollectionMode collectionMode, bool recoveredInPos)
    {
        var orderId = Guid.NewGuid();
        var claimId = Guid.NewGuid();
        var ordersWarehouseId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT dbo.Warehouses(
                  WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,
                  IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive,CreatedAt)
                VALUES(
                  @OrdersWarehouseId,@BusinessId,@OrdersWarehouseCode,N'Pedidos prueba',0,
                  1,0,0,0,1,SYSDATETIMEOFFSET());

                INSERT dbo.InventoryBalances(
                  BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,
                  InventoryValue,LastProcessingSequence,UpdatedAt)
                VALUES(@BusinessId,@OrdersWarehouseId,@ProductId,1,5000,5000,1,SYSDATETIMEOFFSET());

                INSERT dbo.Orders(
                  OrderId,BusinessId,CostCenterId,Source,FulfillmentMode,Status,WarehouseId,
                  CustomerNameSnapshot,CustomerDocumentSnapshot,Currency,
                  Subtotal,DiscountTotal,Total,CustomerConfirmed,
                  ExternalDocumentNumber,OrdersWarehouseId,ExternalStatus,CustomAttributesJson,CreatedAt)
                VALUES(
                  @OrderId,@BusinessId,@BusinessId,0,0,2,@WarehouseId,N'Cliente POS',N'900100200',N'COP',
                  10000,0,10000,1,@OrderNumber,@OrdersWarehouseId,N'InventoryReleasedForInvoice',@Attributes,SYSUTCDATETIME());

                INSERT dbo.OrderItems(
                  OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,
                  ProductNameSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,
                  DocumentUnitCost,DiscountAmount,LineTotal,CreatedAt)
                VALUES(
                  NEWID(),@OrderId,@BusinessId,@ProductId,N'P-E2E',N'P-E2E',
                  N'Producto pedido POS',N'EA',1,10000,6000,0,10000,SYSUTCDATETIME());

                INSERT dbo.OrderClaims(
                  OrderClaimId,BusinessId,WarehouseId,OrderId,WorkSessionId,DeviceId,UserId,
                  ClaimedAt,ExpiresAt,ReleasedAt,GuardedCheckout)
                VALUES(
                  @ClaimId,@BusinessId,@WarehouseId,@OrderId,@WorkSessionId,@DeviceId,@UserId,
                  SYSDATETIMEOFFSET(),DATEADD(minute,10,SYSDATETIMEOFFSET()),NULL,@Guarded);
                """;
            seed.Parameters.AddWithValue("@OrderId", orderId);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            seed.Parameters.AddWithValue("@WorkSessionId", fixture.WorkSessionId);
            seed.Parameters.AddWithValue("@ProductId", fixture.ProductId);
            seed.Parameters.AddWithValue("@OrderNumber", $"PED-POS-{orderId:N}");
            seed.Parameters.AddWithValue("@ClaimId", claimId);
            seed.Parameters.AddWithValue("@OrdersWarehouseId", ordersWarehouseId);
            seed.Parameters.AddWithValue("@OrdersWarehouseCode", $"PED-{ordersWarehouseId:N}"[..32]);
            seed.Parameters.AddWithValue("@Attributes", System.Text.Json.JsonSerializer.Serialize(new { ordersWarehouseId }));
            seed.Parameters.AddWithValue("@DeviceId", fixture.DeviceId);
            seed.Parameters.AddWithValue("@UserId", fixture.UserId);
            seed.Parameters.AddWithValue("@Guarded", recoveredInPos);
            await seed.ExecuteNonQueryAsync();
        }

        var sale = (recoveredInPos ? fixture.CreateMultiRateRequest(186) : fixture.CreateValidRequest(184 + (int)collectionMode)) with
        { SourceOrderId = orderId, CollectionMode = collectionMode, OrderRecoveryClaimId = recoveredInPos ? claimId : null };
        if (recoveredInPos)
        {
            using var device = fixture.CreateClient();
            device.DefaultRequestHeaders.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
            device.DefaultRequestHeaders.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
            device.DefaultRequestHeaders.Add("X-Auraly-User-Id", fixture.UserId.ToString("D"));
            device.DefaultRequestHeaders.Add("X-Auraly-Business-Id", fixture.BusinessId.ToString("D"));
            device.DefaultRequestHeaders.Add("X-Auraly-Work-Session-Id", fixture.WorkSessionId.ToString("D"));
            using var prepared = await device.PostAsJsonAsync($"/api/commerce/v1/orders/{orderId:D}/claim/prepare-checkout",
                new Auraly.Contracts.Orders.PrepareRecoveredOrderCheckoutRequest(fixture.WorkSessionId, fixture.UserId, claimId, sale.DocumentId));
            Assert.True(prepared.IsSuccessStatusCode, await prepared.Content.ReadAsStringAsync());
        }
        using var client = fixture.CreateClient();
        using (var upload = fixture.CreateUploadMessage(sale))
        using (var response = await client.SendAsync(upload))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var receipt = await response.Content.ReadFromJsonAsync<PosSaleUploadResponse>();
            Assert.NotNull(receipt);
            Assert.Equal(PosSaleRemoteStatuses.FiscalVerified, receipt.Status);
        }
        await AssertProcessingCompletedAsync(sale.DocumentId);

        using (var duplicate = fixture.CreateUploadMessage(sale))
        using (var response = await client.SendAsync(duplicate))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var receipt = await response.Content.ReadFromJsonAsync<PosSaleUploadResponse>();
            Assert.NotNull(receipt);
            Assert.Equal(PosSaleRemoteStatuses.AlreadyProcessed, receipt.Status);
        }

        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks
               WHERE OrderId=@OrderId AND DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.OrderClaims
               WHERE OrderClaimId=@ClaimId AND ReleasedAt IS NOT NULL),
              (SELECT COUNT(*) FROM dbo.InventoryMovements
               WHERE DocumentId=@DocumentId AND MovementType=N'Sale'),
              (SELECT COUNT(*) FROM dbo.InventoryMovements
               WHERE DocumentId=@DocumentId AND MovementType=N'Sale' AND WarehouseId=@OrdersWarehouseId),
              (SELECT COUNT(*) FROM dbo.InventoryMovements
               WHERE DocumentId=@DocumentId AND MovementType=N'TransferOut' AND WarehouseId=@OrdersWarehouseId),
              (SELECT COUNT(*) FROM dbo.InventoryMovements
               WHERE DocumentId=@DocumentId AND MovementType IN (N'TransferIn',N'Sale') AND WarehouseId=@SalesWarehouseId),
              (SELECT CollectionMode FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE DocumentId=@DocumentId),
              (SELECT ContractVersion FROM dbo.DocumentProcessingPayloads WHERE DocumentId=@DocumentId);
            """;
        verify.Parameters.AddWithValue("@OrderId", orderId);
        verify.Parameters.AddWithValue("@DocumentId", sale.DocumentId);
        verify.Parameters.AddWithValue("@ClaimId", claimId);
        verify.Parameters.AddWithValue("@OrdersWarehouseId", ordersWarehouseId);
        verify.Parameters.AddWithValue("@SalesWarehouseId", fixture.WarehouseId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(recoveredInPos ? 2 : 1, reader.GetInt32(2));
        Assert.Equal(recoveredInPos ? 0 : 1, reader.GetInt32(3));
        Assert.Equal(recoveredInPos ? 1 : 0, reader.GetInt32(4));
        Assert.Equal(recoveredInPos ? 3 : 0, reader.GetInt32(5));
        Assert.Equal(collectionMode.ToString(), reader.GetString(6));
        Assert.Equal(collectionMode == SaleCollectionMode.Session ? sale.Payments.Count : 0, reader.GetInt32(7));
        Assert.Equal(recoveredInPos ? (short)3 : (short)2, reader.GetInt16(8));
    }

    private async Task AssertProcessingCompletedAsync(Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.ProcessingStatus,j.Status,j.LastError
            FROM dbo.SalesDocuments d
            JOIN dbo.DocumentProcessingJobs j
              ON j.DocumentId=d.DocumentId AND j.DocumentType=d.DocumentType
            WHERE d.DocumentId=@DocumentId;
            """;
        command.Parameters.AddWithValue("@DocumentId", documentId);
        string? documentStatus = null;
        string? jobStatus = null;
        string? error = null;
        for (var attempt = 0; attempt < 150; attempt++)
        {
            await using (var reader = await command.ExecuteReaderAsync())
            {
                if (await reader.ReadAsync())
                {
                    documentStatus = reader.GetString(0);
                    jobStatus = reader.GetString(1);
                    error = reader.IsDBNull(2) ? null : reader.GetString(2);
                }
            }
            if (documentStatus == "Completed" && jobStatus == "Completed")
                return;
            if (documentStatus == "Failed" || jobStatus == "Failed")
                break;
            await Task.Delay(100);
        }
        Assert.Fail(
            $"Document status: {documentStatus ?? "missing"}; job status: {jobStatus ?? "missing"}; error: {error}");
    }
}
