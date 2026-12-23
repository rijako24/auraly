using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Application.Orders;
using Auraly.Application.Sales;
using Auraly.Application.WorkSessions;
using Auraly.Contracts.WorkSessions;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Expenses;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Auraly.Commerce.Accounting.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using PaymentTransactionStatus = Auraly.Platform.Domain.Enums.PaymentTransactionStatus;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class OrderBatchInvoiceTests(
    ServerSliceFixture fixture,
    ITestOutputHelper output)
{
    [Theory]
    [InlineData(PosSaleDocumentTypes.Invoice, true)]
    [InlineData(PosSaleDocumentTypes.Receipt, false)]
    public async Task Enrolled_order_invoice_replays_the_server_snapshot_without_a_second_sale(
        string documentType, bool hasHistoricalWarehouse)
    {
        var userId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        await fixture.SeedConfirmedOrdersForInvoiceAsync(userId, workSessionId, orderId, Guid.NewGuid(), fixture.DeviceId);
        if (!hasHistoricalWarehouse)
        {
            await using var sessionConnection = new SqlConnection(fixture.ConnectionString);
            await sessionConnection.OpenAsync();
            await using var seed = new SqlCommand(
                "UPDATE dbo.WorkSessions SET WarehouseId=NULL WHERE WorkSessionId=@Session;", sessionConnection);
            seed.Parameters.AddWithValue("@Session", workSessionId);
            await seed.ExecuteNonQueryAsync();
        }

        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
        client.DefaultRequestHeaders.Add("X-Auraly-User-Id", userId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Auraly-Business-Id", fixture.BusinessId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Auraly-Work-Session-Id", workSessionId.ToString("D"));
        var request = new InvoiceOrdersRequest(workSessionId, fixture.WarehouseId, userId,
            [orderId], "Cash", null, documentType);
        if (!hasHistoricalWarehouse)
        {
            var otherUser = Guid.NewGuid();
            using var wrongCashier = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/orders/invoice")
            {
                Content = JsonContent.Create(request with { UserId = otherUser })
            };
            wrongCashier.Headers.Add("X-Auraly-User-Id", otherUser.ToString("D"));
            wrongCashier.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            using var denied = await client.SendAsync(wrongCashier);
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
        }
        var key = Guid.NewGuid().ToString("D");
        var response = await InvoiceAsync(client, request, key);
        var issued = Assert.Single(response.Results);
        Assert.Equal("Invoiced", issued.Status);
        Assert.Equal("PED-LOTE-01", issued.OrderNumber);
        var sale = Assert.IsType<DeviceOrderInvoiceSale>(issued.LocalSale).Snapshot;
        Assert.Equal(issued.DocumentId, sale.DocumentId);
        Assert.Equal(workSessionId, sale.WorkSessionId);
        Assert.Equal(fixture.WarehouseId, sale.WarehouseId);
        Assert.Equal(fixture.BusinessId, sale.CostCenterId);
        Assert.Equal(orderId, sale.SourceOrderId);
        Assert.Equal(10_000m, Assert.Single(sale.Payments).Amount);
        Assert.Equal(documentType, sale.DocumentNumber.DocumentType);
        Assert.Equal(documentType == PosSaleDocumentTypes.Invoice, sale.FiscalSnapshot is not null);

        var replay = await InvoiceAsync(client, request, key);
        Assert.True(replay.IsReplay);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        // Reproduce a shutdown after accepting the sale, before acknowledging its checkout and batch.
        await using (var interrupt = new SqlCommand("""
            UPDATE dbo.OnlineSalesCheckoutReceipts SET Status=N'Prepared',CompletedAt=NULL WHERE DocumentId=@DocumentId;
            UPDATE dbo.OrderInvoiceBatchReceipts
            SET Status=N'Processing',CompletedCount=0,ResultJson=NULL,CompletedAt=NULL,LeaseExpiresAt=CreatedAt
            WHERE OperationId=@OperationId;
            """, connection))
        {
            interrupt.Parameters.AddWithValue("@DocumentId", sale.DocumentId);
            interrupt.Parameters.AddWithValue("@OperationId", response.OperationId);
            await interrupt.ExecuteNonQueryAsync();
        }
        var recovered = await InvoiceAsync(client, request, key);
        Assert.Equal("AlreadyInvoiced", Assert.Single(recovered.Results).Status);
        foreach (var reply in new[] { replay, recovered })
            Assert.Equal(PosSaleContractSerializer.Serialize(sale),
                PosSaleContractSerializer.Serialize(Assert.IsType<DeviceOrderInvoiceSale>(Assert.Single(reply.Results).LocalSale).Snapshot));

        await using var verify = new SqlCommand("""
            SELECT COUNT(DISTINCT sale.DocumentId),COUNT(DISTINCT entry.EntryId)
            FROM dbo.SalesDocuments sale
            JOIN dbo.OrderInvoiceLinks link ON link.DocumentId=sale.DocumentId
            LEFT JOIN dbo.AccountingEntries entry ON entry.SourceDocumentId=sale.DocumentId AND entry.BusinessId=sale.BusinessId
            WHERE link.OrderId=@OrderId AND sale.WorkSessionId=@WorkSessionId;
            """, connection);
        verify.Parameters.AddWithValue("@OrderId", orderId);
        verify.Parameters.AddWithValue("@WorkSessionId", workSessionId);
        await using var row = await verify.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(1, row.GetInt32(0));
        Assert.Equal(1, row.GetInt32(1));
    }

    [Fact]
    public async Task Batch_invoice_preserves_each_order_cost_center_and_replay_keeps_it()
    {
        var user=Guid.NewGuid();var session=Guid.NewGuid();var first=Guid.NewGuid();var second=Guid.NewGuid();
        await SeedAsync(user,session,first,second);
        var center=Guid.NewGuid();
        await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();
        await using(var create=new SqlCommand("""
            INSERT dbo.AccountingCostCenters(CostCenterId,TenantId,Code,Name,IsActive,CreatedAt)
            VALUES(@Center,@Tenant,@Code,N'Caja de pedidos',1,SYSUTCDATETIME());
            UPDATE dbo.Orders SET CostCenterId=@Center WHERE OrderId=@First;
            """,connection))
        {
            create.Parameters.AddWithValue("@First",first);
            create.Parameters.AddWithValue("@Center",center);create.Parameters.AddWithValue("@Tenant",fixture.TenantId);
            create.Parameters.AddWithValue("@Code","PED-"+center.ToString("N")[..12]);await create.ExecuteNonQueryAsync();
        }
        using var client=fixture.CreateUserClient(user,CommercePermissionCodes.SalesCreate,OrderPermissionCodes.Read,OrderPermissionCodes.Recover,OrderPermissionCodes.Invoice);
        var request=new InvoiceOrdersRequest(session,fixture.WarehouseId,user,[first,second],"Cash",null,
            DocumentType:PosSaleDocumentTypes.Receipt,CostCenterId:center);
        var key="batch-center-"+Guid.NewGuid().ToString("N");
        var result=await InvoiceAsync(client,request,key);
        Assert.Equal(2,result.CompletedCount);
        var replay=await InvoiceAsync(client,request,key);Assert.True(replay.IsReplay);
        Assert.Equal(result.Results.Select(row=>row.DocumentId),replay.Results.Select(row=>row.DocumentId));
        await using var verify=new SqlCommand("""
            SELECT sale.DocumentId,sale.CostCenterId,COUNT(DISTINCT entry.EntryId),
              SUM(line.Debit-line.Credit),COUNT(DISTINCT line.CostCenterId),MIN(CONVERT(nvarchar(36),line.CostCenterId))
            FROM dbo.SalesDocuments sale
            JOIN dbo.AccountingEntries entry ON entry.SourceDocumentId=sale.DocumentId AND entry.BusinessId=sale.BusinessId
            JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
            WHERE sale.DocumentId IN(@First,@Second) GROUP BY sale.DocumentId,sale.CostCenterId;
            """,connection);
        verify.Parameters.AddWithValue("@First",result.Results[0].DocumentId!.Value);
        verify.Parameters.AddWithValue("@Second",result.Results[1].DocumentId!.Value);
        await using var rows=await verify.ExecuteReaderAsync();var count=0;
        while(await rows.ReadAsync())
        {
            var expected = rows.GetGuid(0) == result.Results[0].DocumentId ? center : fixture.BusinessId;
            count++;Assert.Equal(expected,rows.GetGuid(1));Assert.Equal(1,rows.GetInt32(2));
            Assert.Equal(0m,rows.GetDecimal(3));Assert.Equal(1,rows.GetInt32(4));Assert.Equal(expected,Guid.Parse(rows.GetString(5)));
        }
        Assert.Equal(2,count);
    }

    [Theory]
    [InlineData(900000L,"COP")]
    [InlineData(1000000L,"USD")]
    public Task Confirmed_payment_does_not_invent_extra_amount_or_convert_currency(long amountInCents,string currency)
        =>Conversational_payment_state_preserves_amount_and_all_order_sales_use_issuing_session(
            PaymentTransactionStatus.Confirmed,false,amountInCents,currency);

    [Theory]
    [InlineData(PaymentTransactionStatus.Created)]
    [InlineData(PaymentTransactionStatus.Confirmed)]
    [InlineData(PaymentTransactionStatus.Failed)]
    [InlineData(PaymentTransactionStatus.Refunded)]
    [InlineData(PaymentTransactionStatus.Confirmed,true)]
    public async Task Conversational_payment_state_preserves_amount_and_all_order_sales_use_issuing_session(
        PaymentTransactionStatus status,bool foreignPayment=false,long amountInCents=1000000,string currency="COP")
    {
        var userId=Guid.NewGuid();var session=Guid.NewGuid();var order=Guid.NewGuid();
        await SeedAsync(userId,session,order,Guid.NewGuid());
        using var admin=fixture.CreateAdminClient(AccountingPermissionCodes.Read,AccountingPermissionCodes.Configure,AccountingPermissionCodes.Activate);
        using(var defaults=await admin.PutAsync("/api/commerce/v1/accounting/defaults",null))defaults.EnsureSuccessStatusCode();
        using(var activated=await admin.PostAsJsonAsync("/api/commerce/v1/accounting/activate",new ActivateAccountingRequest(new(2026,1,1),"COP","ZeroDeclared")))activated.EnsureSuccessStatusCode();
        var bank=Guid.NewGuid();
        var types=(await admin.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/bank-account-type"))!;
        using(var created=await admin.PutAsJsonAsync($"/api/commerce/v1/accounting/bank-accounts/{bank}",
            new SaveBankAccountRequest(bank,null,types.Single(type=>type.Code=="Checking").Id,"Banco del pago confirmado",bank.ToString("N"),"Pago confirmado",false,true,null)))
            Assert.True(created.IsSuccessStatusCode,await created.Content.ReadAsStringAsync());
        await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture,admin,"1119","Asset","Bank","Debit",bank);
        await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();
        await using(var seed=new SqlCommand("""
            IF @PaymentBusiness<>@Business
              INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
              VALUES(@PaymentBusiness,@Tenant,N'Sede ajena al pedido',N'',N'',N'',N'',N'');
            INSERT dbo.PaymentTransactions(PaymentTransactionId,BusinessId,PaymentReferenceId,AmountInCents,Currency,Status,Source,ConfirmedAt,CheckoutKind,SubjectType,SubjectId)
            VALUES(@Payment,@PaymentBusiness,CONVERT(nvarchar(36),@Payment),@Amount,@Currency,@Status,1,
              CASE WHEN @Status=@Confirmed THEN SYSUTCDATETIME() END,@Kind,N'Order',@Order);
            UPDATE dbo.Orders SET Source=0,PaymentTransactionId=@Payment,ExternalDocumentNumber=@Number WHERE OrderId=@Order AND BusinessId=@Business;
            """,connection))
        {
            seed.Parameters.AddWithValue("@Payment",Guid.NewGuid());seed.Parameters.AddWithValue("@Business",fixture.BusinessId);
            seed.Parameters.AddWithValue("@PaymentBusiness",foreignPayment?Guid.NewGuid():fixture.BusinessId);seed.Parameters.AddWithValue("@Tenant",fixture.TenantId);
            seed.Parameters.AddWithValue("@Status",(int)status);seed.Parameters.AddWithValue("@Confirmed",(int)PaymentTransactionStatus.Confirmed);
            seed.Parameters.AddWithValue("@Amount",amountInCents);seed.Parameters.AddWithValue("@Currency",currency);
            seed.Parameters.AddWithValue("@Kind",(int)Auraly.Platform.Domain.Enums.CheckoutKind.Order);seed.Parameters.AddWithValue("@Number",$"PED-PAY-{order:N}");
            seed.Parameters.AddWithValue("@Order",order);await seed.ExecuteNonQueryAsync();
        }
        using var client=fixture.CreateUserClient(userId,CommercePermissionCodes.SalesCreate,OrderPermissionCodes.Read,OrderPermissionCodes.Recover,OrderPermissionCodes.Invoice);
        var detail=(await client.GetFromJsonAsync<OrderDetail>($"/api/commerce/v1/orders/{order}"))!;
        Assert.Equal(foreignPayment?null:status.ToString(),detail.PaymentStatus);
        var confirmed=status==PaymentTransactionStatus.Confirmed&&!foreignPayment;
        var search=Uri.EscapeDataString(detail.OrderNumber);
        var matching=(await client.GetFromJsonAsync<OrderPage>($"/api/commerce/v1/orders?page=1&pageSize=10&orderNumber={search}&hasPendingBalance={!confirmed}"))!;
        Assert.Equal(order,Assert.Single(matching.Items).OrderId);
        Assert.Empty((await client.GetFromJsonAsync<OrderPage>($"/api/commerce/v1/orders?page=1&pageSize=10&orderNumber={search}&hasPendingBalance={confirmed}"))!.Items);
        var request=new InvoiceOrdersRequest(session,fixture.WarehouseId,userId,[order],"Transfer","TRANSFER-EXISTENTE",
            DocumentType:PosSaleDocumentTypes.Receipt,BankAccountId:bank);
        async Task<(int Entries,int Inventory,int Money)> FinancialCountsAsync()
        {
            await using var count=new SqlCommand("""
                SELECT (SELECT COUNT(*) FROM dbo.AccountingEntries WHERE BusinessId=@Business),
                  (SELECT COUNT(*) FROM dbo.InventoryMovements WHERE BusinessId=@Business),
                  (SELECT COUNT(*) FROM dbo.WorkSessionMovements movement JOIN dbo.WorkSessions session ON session.WorkSessionId=movement.WorkSessionId WHERE session.BusinessId=@Business);
                """,connection);
            count.Parameters.AddWithValue("@Business",fixture.BusinessId);
            await using var rows=await count.ExecuteReaderAsync();Assert.True(await rows.ReadAsync());
            return(rows.GetInt32(0),rows.GetInt32(1),rows.GetInt32(2));
        }
        var before=await FinancialCountsAsync();
        var key=Guid.NewGuid().ToString("N");
        var issued=await InvoiceAsync(client,request,key);
        if(foreignPayment || confirmed&&(amountInCents!=1000000||currency!="COP"))
        {
            var rejected=Assert.Single(issued.Results);Assert.Null(rejected.DocumentId);
            Assert.Contains(foreignPayment?"no pertenece a esta sede":"pago confirmado",rejected.Error??"",StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before,await FinancialCountsAsync());
            await using var noDocument=new SqlCommand("""
                SELECT (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks WHERE OrderId=@Order),
                  (SELECT COUNT(*) FROM dbo.OnlineSalesCheckoutReceipts WHERE SourceOrderId=@Order),
                  payment.AmountInCents,payment.Currency
                FROM dbo.Orders source JOIN dbo.PaymentTransactions payment ON payment.PaymentTransactionId=source.PaymentTransactionId
                WHERE source.OrderId=@Order;
                """,connection);
            noDocument.Parameters.AddWithValue("@Order",order);
            await using var data=await noDocument.ExecuteReaderAsync();Assert.True(await data.ReadAsync());
            Assert.Equal(0,data.GetInt32(0));Assert.Equal(0,data.GetInt32(1));Assert.Equal(amountInCents,data.GetInt64(2));Assert.Equal(currency,data.GetString(3));
            return;
        }
        var document=Assert.Single(issued.Results).DocumentId!.Value;
        var replay=await InvoiceAsync(client,request,key);Assert.True(replay.IsReplay);
        for(var attempt=0;attempt<100;attempt++)
        {
            await using var ready=new SqlCommand("SELECT COUNT(*) FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id AND DebitTotal=CreditTotal",connection);
            ready.Parameters.AddWithValue("@Id",document);
            if(Convert.ToInt32(await ready.ExecuteScalarAsync())>0)break;
            await Task.Delay(50);
        }
        await using var verify=new SqlCommand("""
            SELECT sale.CollectionMode,
              (SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE DocumentId=sale.DocumentId AND WorkSessionId=@Session AND PaymentMethodCode=N'Transfer' AND Amount=10000),
              (SELECT COUNT(*) FROM dbo.SalesPayments WHERE DocumentId=sale.DocumentId AND MethodCode=N'Transfer' AND Amount=10000),
              (SELECT COUNT(*) FROM dbo.Receivables WHERE SourceDocumentId=sale.DocumentId),
              (SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=sale.DocumentId AND MovementType=N'Sale'),sale.ProcessingStatus,
              (SELECT COUNT(*) FROM dbo.AccountingEntries WHERE SourceDocumentId=sale.DocumentId AND DebitTotal=CreditTotal)
            FROM dbo.SalesDocuments sale WHERE sale.DocumentId=@Id;
            """,connection);
        verify.Parameters.AddWithValue("@Id",document);verify.Parameters.AddWithValue("@Session",session);
        await using var reader=await verify.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());
        Assert.Equal("Completed",reader.GetString(5));
        Assert.Equal("Session",reader.GetString(0));Assert.Equal(1,reader.GetInt32(1));Assert.Equal(1,reader.GetInt32(2));
        Assert.Equal(0,reader.GetInt32(3));Assert.Equal(1,reader.GetInt32(4));
        Assert.Equal(1,reader.GetInt32(6));
    }

    [Theory]
    [InlineData("Cash")]
    [InlineData("DebitCard")]
    [InlineData("CreditCard")]
    [InlineData("Transfer")]
    public async Task Batch_invoice_keeps_the_configured_form_and_evidence_and_replay_does_not_duplicate_the_sale(string method)
    {
        var userId = Guid.NewGuid(); var session = Guid.NewGuid(); var orderId = Guid.NewGuid();
        await SeedAsync(userId, session, orderId, Guid.NewGuid());
        using var admin = fixture.CreateAdminClient(CatalogPermissionCodes.Read, CatalogPermissionCodes.Update,
            AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure);
        Guid? bankId = null;
        if (method == "Transfer")
        {
            bankId = Guid.NewGuid();
            var bankTypes = (await admin.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/bank-account-type"))!;
            using var bank = await admin.PutAsJsonAsync($"/api/commerce/v1/accounting/bank-accounts/{bankId}",
                new SaveBankAccountRequest(bankId.Value, null, bankTypes.Single(type => type.Code == "Checking").Id,
                    "Banco del lote", bankId.Value.ToString("N"), "Banco del lote", false, true, null));
            Assert.True(bank.IsSuccessStatusCode, await bank.Content.ReadAsStringAsync());
        }
        var account = method == "Cash" ? await PortfolioOriginalAccountScenario.CreateCashAuxiliaryAsync(fixture, admin)
            : await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, admin,
                method == "Transfer" ? "1119" : "1399", "Asset", method == "Transfer" ? "Bank" : "CardClearing", "Debit", bankId);
        var types = (await admin.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/payment-method"))!;
        var save = new SavePaymentMethodRequest(Guid.NewGuid(), $"BATCH-{Guid.NewGuid():N}", "Caja del lote",
            types.Single(type => type.Code == method).Id, account.AccountId, true, false, false, false, true, 10,
            BankAccountId: bankId);
        using var created = await admin.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{save.PaymentMethodId}", save);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var form = (await created.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!.Method;
        using var client = fixture.CreateUserClient(userId, CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read, OrderPermissionCodes.Recover, OrderPermissionCodes.Invoice);
        var card = method is "DebitCard" or "CreditCard";
        var franchise = card ? (await admin.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/card-franchise"))!.First().Code : null;
        var request = new InvoiceOrdersRequest(session, fixture.WarehouseId, userId, [orderId], method, method == "Transfer" ? "TRANSFER-123" : null,
            DocumentType: PosSaleDocumentTypes.Receipt, PaymentMethodId: form.PaymentMethodId, PaymentMethodVersion: form.Version,
            PaymentFormCode: form.Code, PaymentFormName: form.Name, AccountId: form.AccountId,
            BankAccountId: bankId, CardFranchiseCode: franchise, ApprovalNumber: card ? "APPROVAL-123" : null);
        var key = Guid.NewGuid().ToString("N");
        InvoiceOrdersResponse result;
        fixture.PauseDocumentProcessing();
        try
        {
            result = await InvoiceAsync(client, request, key);
            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);
        }
        finally { fixture.ResumeDocumentProcessing(); }
        Assert.Equal("Completed", result.Status);
        var invoice = Assert.Single(result.Results);
        var replay = await InvoiceAsync(client, request, key);
        Assert.True(replay.IsReplay); Assert.Equal(result.OperationId, replay.OperationId);
        if (card)
        {
            using var changed = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/orders/invoice") {
                Content = JsonContent.Create(request with { ApprovalNumber = "DIFFERENT-APPROVAL" }) };
            changed.Headers.Add("Idempotency-Key", key);
            using var conflict = await client.SendAsync(changed);
            Assert.Equal(System.Net.HttpStatusCode.Conflict, conflict.StatusCode);
        }
        await using var connection = new SqlConnection(fixture.ConnectionString); await connection.OpenAsync();
        await using var query = new SqlCommand("""
            SELECT payment.PaymentMethodId,payment.PaymentMethodCode,
              (SELECT COUNT(*) FROM dbo.SalesPayments WHERE DocumentId=@Document),
              (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks WHERE OrderId=@Order),
              (SELECT Status FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Document),
              (SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Document),
              payment.AccountId,
              (SELECT COUNT(*) FROM dbo.AccountingEntries entry JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
                WHERE entry.SourceDocumentId=@Document AND entry.DebitTotal=entry.CreditTotal
                  AND line.AccountId=@Account AND line.Debit=payment.Amount),
              payment.CardFranchiseCode,payment.ApprovalNumber,payment.Reference,payment.BankAccountId
            FROM dbo.SalesPayments payment WHERE DocumentId=@Document;
            """, connection);
        query.Parameters.AddWithValue("@Document", invoice.DocumentId); query.Parameters.AddWithValue("@Order", orderId);
        query.Parameters.AddWithValue("@Account",form.AccountId);
        await using var reader = await query.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync());
        Assert.Equal(form.PaymentMethodId, reader.GetGuid(0)); Assert.Equal(form.Code, reader.GetString(1));
        Assert.Equal(1, reader.GetInt32(2)); Assert.Equal(1, reader.GetInt32(3));
        Assert.Equal("Completed", reader.GetString(4)); Assert.Equal(1, reader.GetInt32(5));
        Assert.Equal(form.AccountId,reader.GetGuid(6)); Assert.Equal(1,reader.GetInt32(7));
        Assert.Equal(franchise, reader.IsDBNull(8) ? null : reader.GetString(8));
        Assert.Equal(request.ApprovalNumber, reader.IsDBNull(9) ? null : reader.GetString(9));
        Assert.Equal(request.PaymentReference, reader.IsDBNull(10) ? null : reader.GetString(10));
        Assert.Equal(bankId, reader.IsDBNull(11) ? (Guid?)null : reader.GetGuid(11));
        Assert.False(await reader.ReadAsync());
        await reader.CloseAsync();
        await using var attribution = new SqlCommand("""
            SELECT CollectionMode,WorkSessionId,
              (SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE DocumentId=@Document)
            FROM dbo.SalesDocuments WHERE DocumentId=@Document;
            """, connection);
        attribution.Parameters.AddWithValue("@Document", invoice.DocumentId);
        await using var attributed = await attribution.ExecuteReaderAsync();
        Assert.True(await attributed.ReadAsync()); Assert.Equal("Session", attributed.GetString(0));
        Assert.Equal(session, attributed.GetGuid(1)); Assert.Equal(1, attributed.GetInt32(2));
        await attributed.CloseAsync();
        using var scope = fixture.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<WorkSessionService>();
        var preview = await sessions.PreviewClosureAsync(new WorkSessionIdentity(userId, fixture.TenantId,
            new HashSet<string>{WorkSessionPermissionCodes.Read}, fixture.BusinessId), session);
        Assert.Equal(10000m, preview.TotalSales); Assert.Equal(method=="Cash"?10000m:0m, preview.ExpectedCash);
        Assert.Equal(10000m,preview.PaymentTotals.Sum(total=>total.NetAmount));
    }

    [Fact]
    public async Task Quota_failure_leaves_order_unprepared_and_a_new_request_can_invoice_it()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, Guid.NewGuid());
        using var client = fixture.CreateUserClient(
            userId, CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read, OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var request = new InvoiceOrdersRequest(
            workSessionId, fixture.WarehouseId, userId, [orderId], "Cash", null);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        int previousLimit;
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = """
                SELECT DianDocumentMonthlyLimit FROM billing.TenantSubscriptions
                WHERE TenantId=@TenantId;
                """;
            read.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            previousLimit = Convert.ToInt32(await read.ExecuteScalarAsync());
        }
        async Task SetLimitAsync(int limit)
        {
            await using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE billing.TenantSubscriptions SET DianDocumentMonthlyLimit=@Limit
                WHERE TenantId=@TenantId;
                """;
            update.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            update.Parameters.AddWithValue("@Limit", limit);
            await update.ExecuteNonQueryAsync();
        }

        fixture.PauseDocumentProcessing();
        try
        {
            await SetLimitAsync(0);
            var failed = await InvoiceAsync(client, request, $"quota-fail-{Guid.NewGuid():N}");
            Assert.Equal("Failed", failed.Status);
            Assert.Contains("No hay cupo", Assert.Single(failed.Results).Error);

            await using (var check = connection.CreateCommand())
            {
                check.CommandText = """
                    SELECT (SELECT COUNT(*) FROM dbo.OnlineSalesCheckoutReceipts
                            WHERE SourceOrderId=@OrderId),
                           (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks
                            WHERE OrderId=@OrderId),
                           (SELECT Status FROM dbo.Orders WHERE OrderId=@OrderId);
                    """;
                check.Parameters.AddWithValue("@OrderId", orderId);
                await using var reader = await check.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0, reader.GetInt32(0));
                Assert.Equal(0, reader.GetInt32(1));
                Assert.Equal(2, reader.GetInt32(2));
            }

            await SetLimitAsync(previousLimit);
            var retry = await InvoiceAsync(client, request, $"quota-retry-{Guid.NewGuid():N}");
            Assert.Equal("Completed", retry.Status);
            Assert.Equal("Invoiced", Assert.Single(retry.Results).Status);
            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);
        }
        finally
        {
            await SetLimitAsync(previousLimit);
            fixture.ResumeDocumentProcessing();
        }
    }

    [Fact]
    public async Task Abandoning_an_unissued_order_releases_its_preparation_and_quota_once()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, Guid.NewGuid());
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var prepare = connection.CreateCommand())
        {
            prepare.CommandText = """
                DECLARE @Reserved bit;
                EXEC dbo.TenantDianDocumentQuotaReserve
                    @BusinessId=@BusinessId,@DocumentId=@DocumentId,
                    @DocumentKind=N'Invoice',@Now=@Now,@Reserved=@Reserved OUTPUT;
                IF @Reserved<>1 THROW 51024,N'Expected test quota.',1;
                INSERT dbo.OrderInvoiceBatchReceipts
                  (OperationId,BusinessId,WarehouseId,WorkSessionId,DeviceId,UserId,
                   IdempotencyKey,RequestHash,Status,RequestedCount,CompletedCount,
                   FailedCount,ResultJson,LeaseToken,LeaseExpiresAt,CreatedAt,UpdatedAt)
                VALUES(@OperationId,@BusinessId,@WarehouseId,@WorkSessionId,NULL,@UserId,
                   @BatchKey,REPLICATE('A',64),N'Processing',1,0,0,NULL,NEWID(),
                   DATEADD(minute,5,@Now),@Now,@Now);
                INSERT dbo.OnlineSalesCheckoutReceipts
                  (OnlineSalesCheckoutReceiptId,BusinessId,SourceOrderId,OperationId,
                   IdempotencyKey,RequestHash,DocumentId,PayloadJson,Status,CreatedAt)
                VALUES(NEWID(),@BusinessId,@OrderId,@OperationId,@ReceiptKey,
                   REPLICATE('A',64),@DocumentId,N'{}',N'Prepared',@Now);
                """;
            prepare.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            prepare.Parameters.AddWithValue("@DocumentId", documentId);
            prepare.Parameters.AddWithValue("@Now", DateTimeOffset.UtcNow);
            prepare.Parameters.AddWithValue("@OperationId", operationId);
            prepare.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            prepare.Parameters.AddWithValue("@WorkSessionId", workSessionId);
            prepare.Parameters.AddWithValue("@UserId", userId);
            prepare.Parameters.AddWithValue("@OrderId", orderId);
            prepare.Parameters.AddWithValue("@BatchKey", $"abandon-batch-{operationId:N}");
            prepare.Parameters.AddWithValue("@ReceiptKey", $"abandon-receipt-{operationId:N}");
            await prepare.ExecuteNonQueryAsync();
        }

        int usedBefore;
        await using (var before = connection.CreateCommand())
        {
            before.CommandText = """
                SELECT periodValue.DianDocumentsUsed
                FROM billing.TenantSubscriptionUsagePeriods periodValue
                JOIN billing.TenantDianDocumentUsages usageValue
                  ON usageValue.TenantSubscriptionUsagePeriodId=periodValue.TenantSubscriptionUsagePeriodId
                WHERE usageValue.SourceDocumentId=@DocumentId AND usageValue.DocumentKind=N'Invoice';
                """;
            before.Parameters.AddWithValue("@DocumentId", documentId);
            usedBefore = Convert.ToInt32(await before.ExecuteScalarAsync());
        }

        using var scope = fixture.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOnlineSalesCheckoutStore>();
        var identity = new OnlineSalesUserIdentity(
            userId, fixture.TenantId, new HashSet<string>());
        var source = new OnlineSalesOrderCheckoutSource(
            operationId, orderId, fixture.BusinessId, fixture.WarehouseId,
            workSessionId, null, null, [], []);
        await store.AbandonUnissuedOrderAsync(identity, source, documentId,
            CancellationToken.None);
        await store.AbandonUnissuedOrderAsync(identity, source, documentId,
            CancellationToken.None);

        await using var verify = connection.CreateCommand();
        verify.CommandText = """
            SELECT (SELECT COUNT(*) FROM dbo.OnlineSalesCheckoutReceipts
                    WHERE SourceOrderId=@OrderId),
                   (SELECT Status FROM billing.TenantDianDocumentUsages
                    WHERE SourceDocumentId=@DocumentId AND DocumentKind=N'Invoice'),
                   (SELECT DianDocumentsUsed FROM billing.TenantSubscriptionUsagePeriods periodValue
                    JOIN billing.TenantDianDocumentUsages usageValue
                      ON usageValue.TenantSubscriptionUsagePeriodId=periodValue.TenantSubscriptionUsagePeriodId
                    WHERE usageValue.SourceDocumentId=@DocumentId AND usageValue.DocumentKind=N'Invoice');
            """;
        verify.Parameters.AddWithValue("@OrderId", orderId);
        verify.Parameters.AddWithValue("@DocumentId", documentId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal("Released", reader.GetString(1));
        Assert.Equal(usedBefore - 1, reader.GetInt32(2));
    }

    [Fact]
    public void Legacy_single_charge_member_is_rejected_by_the_batch_contract()
    {
        var json = JsonSerializer.Serialize(new
        {
            workSessionId = Guid.NewGuid(),
            warehouseId = Guid.NewGuid(),
            userId = Guid.NewGuid(),
            orderIds = new[] { Guid.NewGuid() },
            paymentMethodCode = "Cash",
            paymentReference = (string?)null,
            documentType = "SalesInvoice",
            charge = new
            {
                chargeId = Guid.NewGuid(),
                chargeVersion = 1,
                supplierId = Guid.NewGuid(),
                manualAmount = (decimal?)null
            }
        });

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<InvoiceOrdersRequest>(
            json, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task Fractional_order_uses_its_closed_line_total_without_a_rounding_discount()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var arrange = connection.CreateCommand();
            arrange.CommandText = """
                UPDATE dbo.Orders
                SET Subtotal=4602.13,DiscountTotal=0,TaxTotal=0,Total=4602.13
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId;

                UPDATE dbo.OrderItems
                SET Quantity=.3,UnitPrice=15340.45,DiscountAmount=0,
                    TaxAmount=0,LineTotal=4602.13,
                    RawPayloadJson=JSON_MODIFY(
                        JSON_MODIFY(RawPayloadJson,'$.TaxCode','01'),
                        '$.TaxRate',0)
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
                """;
            arrange.Parameters.AddWithValue("@OrderId", orderId);
            arrange.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            Assert.Equal(2, await arrange.ExecuteNonQueryAsync());
        }

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        fixture.PauseDocumentProcessing();
        Guid documentId;
        try
        {
            var response = await InvoiceAsync(
                client,
                new InvoiceOrdersRequest(
                    workSessionId, fixture.WarehouseId, userId, [orderId], "Cash", null),
                $"closed-line-total-{Guid.NewGuid():N}");
            Assert.True(response.Status == "Completed",
                string.Join(" | ", response.Results.Select(result => result.Error)));
            var result = Assert.Single(response.Results);
            Assert.Equal("Invoiced", result.Status);
            documentId = result.DocumentId
                ?? throw new InvalidOperationException("The order did not produce a document.");

            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
        }

        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT line.UnitPrice,line.DiscountAmount,line.UntaxedAmount,line.LineTotal,
                   document.FiscalStatus,receipt.Status
            FROM dbo.SalesDocumentLines line
            JOIN dbo.SalesDocuments document ON document.DocumentId=line.DocumentId
            JOIN dbo.OnlineSalesCheckoutReceipts receipt ON receipt.DocumentId=line.DocumentId
            WHERE line.DocumentId=@DocumentId;
            """;
        verify.Parameters.AddWithValue("@DocumentId", documentId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(15_340.4333m, reader.GetDecimal(0));
        Assert.Equal(0m, reader.GetDecimal(1));
        Assert.Equal(4_602.13m, reader.GetDecimal(2));
        Assert.Equal(4_602.13m, reader.GetDecimal(3));
        Assert.NotEqual("FiscalIntegrityConflict", reader.GetString(4));
        Assert.Equal("Completed", reader.GetString(5));
    }

    [Fact]
    public async Task Generic_order_line_is_invoiced_from_its_snapshot_without_inventory_reinterpretation()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var freeze = connection.CreateCommand();
            freeze.CommandText = """
                UPDATE dbo.OrderItems
                SET ProductCodeSnapshot=N'GEN-CONGELADO',
                    ProductNameSnapshot=N'Servicio congelado del pedido',
                    DescriptionSnapshot=N'Servicio congelado del pedido',
                    IsGenericProductSnapshot=1
                WHERE OrderId=@OrderId;
                """;
            freeze.Parameters.AddWithValue("@OrderId", orderId);
            Assert.Equal(1, await freeze.ExecuteNonQueryAsync());
        }

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        fixture.PauseDocumentProcessing();
        Guid documentId;
        try
        {
            var response = await InvoiceAsync(
                client,
                new InvoiceOrdersRequest(
                    workSessionId, fixture.WarehouseId, userId, [orderId], "Cash", null),
                $"generic-order-{Guid.NewGuid():N}");
            documentId = Assert.Single(response.Results).DocumentId
                ?? throw new InvalidOperationException("The generic order did not produce a document.");
            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
        }

        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT line.IsGenericProductSnapshot,line.ProductCodeSnapshot,line.ProductNameSnapshot,
                   (SELECT COUNT(*) FROM dbo.InventoryMovements movement
                    WHERE movement.DocumentId=line.DocumentId)
            FROM dbo.SalesDocumentLines line
            WHERE line.DocumentId=@DocumentId;
            """;
        verify.Parameters.AddWithValue("@DocumentId", documentId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.Equal("GEN-CONGELADO", reader.GetString(1));
        Assert.Equal("Servicio congelado del pedido", reader.GetString(2));
        Assert.Equal(0, reader.GetInt32(3));
    }

    [Fact]
    public async Task Accepted_order_finishes_processing_after_its_work_session_closes()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [orderId],
            "Cash",
            null);

        fixture.PauseDocumentProcessing();
        try
        {
            var invoice = await InvoiceAsync(
                client,
                command,
                $"closed-session-{Guid.NewGuid():N}");
            var invoiceResult = Assert.Single(invoice.Results);
            Assert.True(
                invoiceResult.DocumentId.HasValue,
                $"Order invoicing failed before document reception: {invoiceResult.Error ?? "no detail"}.");
            var documentId = invoiceResult.DocumentId.Value;
            var queuedSignals = fixture.DrainDocumentSignals();
            if (queuedSignals.Count != 1)
            {
                await using var diagnosticConnection = new SqlConnection(fixture.ConnectionString);
                await diagnosticConnection.OpenAsync();
                await using var diagnostic = diagnosticConnection.CreateCommand();
                diagnostic.CommandText = """
                    SELECT d.ProcessingStatus,d.FiscalStatus,s.ConflictReason
                    FROM dbo.SalesDocuments d
                    LEFT JOIN dbo.FiscalSnapshots s ON s.DocumentId=d.DocumentId
                    WHERE d.DocumentId=@DocumentId;
                    """;
                diagnostic.Parameters.AddWithValue("@DocumentId", documentId);
                await using var diagnosticReader = await diagnostic.ExecuteReaderAsync();
                Assert.True(await diagnosticReader.ReadAsync());
                Assert.Fail(
                    $"Expected one processing signal but found {queuedSignals.Count}. " +
                    $"Document status: {diagnosticReader.GetString(0)}; " +
                    $"fiscal status: {(diagnosticReader.IsDBNull(1) ? "none" : diagnosticReader.GetString(1))}; " +
                    $"conflict: {(diagnosticReader.IsDBNull(2) ? "none" : diagnosticReader.GetString(2))}.");
            }
            var signal = Assert.Single(queuedSignals);

            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var close = connection.CreateCommand();
                close.CommandText = """
                    UPDATE dbo.WorkSessions
                    SET Status=N'Closed',ClosedAt=SYSDATETIMEOFFSET(),
                        LastActivityAt=SYSDATETIMEOFFSET()
                    WHERE WorkSessionId=@WorkSessionId;
                    """;
                close.Parameters.AddWithValue("@WorkSessionId", workSessionId);
                Assert.Equal(1, await close.ExecuteNonQueryAsync());
            }

            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);

            await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
            await verifyConnection.OpenAsync();
            await using var verify = verifyConnection.CreateCommand();
            verify.CommandText = """
                SELECT d.ProcessingStatus,j.Status,w.Status,
                       (SELECT COUNT_BIG(1) FROM dbo.SalesDocuments
                        WHERE DocumentId=@DocumentId)
                FROM dbo.SalesDocuments d
                JOIN dbo.DocumentProcessingJobs j ON j.DocumentId=d.DocumentId
                JOIN dbo.WorkSessions w ON w.WorkSessionId=d.WorkSessionId
                WHERE d.DocumentId=@DocumentId;
                """;
            verify.Parameters.AddWithValue("@DocumentId", documentId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("Completed", reader.GetString(0));
            Assert.Equal("Completed", reader.GetString(1));
            Assert.Equal("Closed", reader.GetString(2));
            Assert.Equal(1, reader.GetInt64(3));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
        }
    }

    [Fact]
    public async Task Selected_orders_create_independent_invoices_exactly_once()
    {
        await WarmCashInvoicePathAsync();

        var userId = Guid.NewGuid();
        var firstOrderId = Guid.NewGuid();
        var secondOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, firstOrderId, secondOrderId);

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [firstOrderId, secondOrderId],
            "Cash",
            null);
        var idempotencyKey = $"orders-{Guid.NewGuid():N}";

        // Production brokers process after checkout has committed. Reproduce that
        // ordering so the durable order/document link already exists when the
        // canonical sales engine consumes each document.
        fixture.PauseDocumentProcessing();
        InvoiceOrdersResponse first;
        var timing = Stopwatch.StartNew();
        try
        {
            first = await InvoiceAsync(client, command, idempotencyKey);
            timing.Stop();
            var queued = fixture.DrainDocumentSignals();
            Assert.True(
                queued.Count == 2,
                $"Expected two processing signals but found {queued.Count}. " +
                string.Join(" | ", first.Results.Select(result =>
                    $"{result.OrderNumber}:{result.Status}:{result.Error ?? "none"}")));
            fixture.ResumeDocumentProcessing();
            foreach (var signal in queued)
                await fixture.DocumentSignals.PublishAsync(signal);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
        }
        Assert.Equal("Completed", first.Status);
        Assert.Equal(2, first.CompletedCount);
        Assert.Equal(0, first.FailedCount);
        Assert.True(
            timing.Elapsed < TimeSpan.FromSeconds(first.CompletedCount),
            $"El lote en efectivo promedió " +
            $"{timing.Elapsed.TotalMilliseconds / first.CompletedCount:N0} ms por factura.");
        output.WriteLine(
            "Facturación masiva en efectivo: {0:N0} ms por factura ({1} documentos).",
            timing.Elapsed.TotalMilliseconds / first.CompletedCount,
            first.CompletedCount);
        Assert.False(first.IsReplay);
        Assert.Equal(2, first.Results.Count);
        Assert.All(first.Results, result =>
        {
            Assert.Equal("Invoiced", result.Status);
            Assert.NotNull(result.DocumentId);
            Assert.NotNull(result.DocumentNumber);
            Assert.NotNull(result.Receipt);
            Assert.Equal(result.DocumentId, result.Receipt!.DocumentId);
        });
        Assert.Equal(
            2,
            first.Results.Select(result => result.DocumentId).Distinct().Count());
        var replay = await InvoiceAsync(client, command, idempotencyKey);
        Assert.True(replay.IsReplay);
        Assert.Equal(first.OperationId, replay.OperationId);
        Assert.Equal(
            first.Results.Select(result => result.DocumentId),
            replay.Results.Select(result => result.DocumentId));
        Assert.All(replay.Results, result => Assert.NotNull(result.Receipt));

        var invoicedPage = await client.GetFromJsonAsync<OrderPage>(
            "/api/commerce/v1/orders?page=1&pageSize=20&status=Invoiced");
        Assert.NotNull(invoicedPage);
        Assert.Contains(invoicedPage.Items, item => item.OrderId == firstOrderId);
        Assert.Contains(invoicedPage.Items, item => item.OrderId == secondOrderId);
        Assert.All(
            invoicedPage.Items.Where(item => item.OrderId == firstOrderId || item.OrderId == secondOrderId),
            item => Assert.Equal("Invoiced", item.Status));

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var verify = connection.CreateCommand();
        verify.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks
               WHERE OrderId IN (@FirstOrderId,@SecondOrderId)),
              (SELECT COUNT(DISTINCT DocumentId) FROM dbo.OrderInvoiceLinks
               WHERE OrderId IN (@FirstOrderId,@SecondOrderId)),
              (SELECT COUNT(*) FROM dbo.OrderInvoiceBatchReceipts
               WHERE OperationId=@OperationId AND Status=N'Completed'),
              (SELECT COUNT(*) FROM dbo.SalesDocuments
               WHERE DocumentId IN (
                 SELECT DocumentId FROM dbo.OrderInvoiceLinks
                 WHERE OrderId IN (@FirstOrderId,@SecondOrderId))
                 AND ProcessingStatus=N'Completed'),
              (SELECT COUNT(*) FROM dbo.Orders
               WHERE OrderId IN (@FirstOrderId,@SecondOrderId) AND TaxTotal<>0),
              (SELECT COUNT(*) FROM dbo.OrderItems
               WHERE OrderId IN (@FirstOrderId,@SecondOrderId) AND TaxAmount<>0);
            """;
        verify.Parameters.AddWithValue("@FirstOrderId", firstOrderId);
        verify.Parameters.AddWithValue("@SecondOrderId", secondOrderId);
        verify.Parameters.AddWithValue("@OperationId", first.OperationId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(2, reader.GetInt32(0));
        Assert.Equal(2, reader.GetInt32(1));
        Assert.Equal(1, reader.GetInt32(2));
        Assert.Equal(2, reader.GetInt32(3));
        Assert.Equal(0, reader.GetInt32(4));
        Assert.Equal(0, reader.GetInt32(5));
    }

    [Fact]
    public async Task Deadlock_after_sale_acceptance_recovers_the_same_document()
    {
        var userId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, Guid.NewGuid());

        using var client = fixture.CreateUserClient(userId, CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read, OrderPermissionCodes.Recover, OrderPermissionCodes.Invoice);
        var request = new InvoiceOrdersRequest(workSessionId, fixture.WarehouseId, userId, [orderId],
            "Cash", null, DocumentType: PosSaleDocumentTypes.Receipt);
        var key = $"order-deadlock-{orderId:N}";
        var trigger = $"TestOrderFinalizationDeadlock_{orderId:N}";
        var gate = $"{trigger}_Gate";
        var marker = $"{trigger}:marker";

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var createGate = new SqlCommand($"""
            CREATE TABLE dbo.[{gate}](Id int NOT NULL PRIMARY KEY, LockValue int NOT NULL);
            INSERT dbo.[{gate}](Id,LockValue) VALUES(1,0);
            """, connection))
            await createGate.ExecuteNonQueryAsync();
        await using (var create = new SqlCommand($"""
            CREATE TRIGGER dbo.[{trigger}] ON dbo.OnlineSalesCheckoutReceipts AFTER UPDATE AS
            BEGIN
              IF NOT EXISTS (SELECT 1 FROM inserted changed JOIN deleted previous
                  ON previous.OnlineSalesCheckoutReceiptId=changed.OnlineSalesCheckoutReceiptId
                  WHERE changed.SourceOrderId='{orderId:D}' AND changed.Status=N'Completed' AND previous.Status=N'Prepared')
                RETURN;

              SET DEADLOCK_PRIORITY LOW;
              DECLARE @Result int;
              EXEC @Result=sys.sp_getapplock @Resource=N'{marker}',@LockMode=N'Exclusive',
                @LockOwner=N'Transaction',@LockTimeout=20000;
              IF @Result<0 THROW 51997,'Could not mark the order finalization transaction.',1;
              UPDATE dbo.[{gate}] SET LockValue=LockValue+1 WHERE Id=1;
            END;
            """, connection))
            await create.ExecuteNonQueryAsync();

        fixture.PauseDocumentProcessing();
        InvoiceOrdersResponse issued;
        try
        {
            Task<InvoiceOrdersResponse> invoice;
            await using (var blocker = (SqlTransaction)await connection.BeginTransactionAsync())
            {
                await using var hold = new SqlCommand($"""
                    UPDATE dbo.[{gate}] SET LockValue=LockValue+1 WHERE Id=1;
                    """, connection, blocker);
                await hold.ExecuteNonQueryAsync();

                invoice = InvoiceAsync(client, request, key);
                await using var forceDeadlock = new SqlCommand("""
                  DECLARE @Deadline datetime2=DATEADD(second,20,SYSUTCDATETIME()),@Result int;
                  WHILE APPLOCK_TEST(N'public',@Marker,N'Exclusive',N'Session')=1
                  BEGIN
                    IF SYSUTCDATETIME()>=@Deadline THROW 51997,'Order finalization did not reach the gate.',1;
                    WAITFOR DELAY '00:00:00.010';
                  END;
                  -- SQL Server's deadlock detection interval can reach five seconds.
                  EXEC @Result=sys.sp_getapplock @Resource=@Marker,@LockMode=N'Exclusive',
                    @LockOwner=N'Transaction',@LockTimeout=15000;
                  IF @Result<0
                  BEGIN
                    DECLARE @Error nvarchar(2048)=CONCAT(N'The order finalization deadlock did not resolve (lock result ',@Result,N').');
                    THROW 51997,@Error,1;
                  END;
                  """, connection, blocker) { CommandTimeout = 45 };
                forceDeadlock.Parameters.AddWithValue("@Marker", marker);
                await forceDeadlock.ExecuteNonQueryAsync();
                await blocker.CommitAsync();
            }
            issued = await invoice;
        }
        finally
        {
            await using var drop = new SqlCommand($"DROP TRIGGER dbo.[{trigger}]; DROP TABLE dbo.[{gate}];", connection);
            fixture.ResumeDocumentProcessing();
            await drop.ExecuteNonQueryAsync();
            foreach (var signal in fixture.DrainDocumentSignals())
                await fixture.DocumentSignals.PublishAsync(signal);
        }

        var invoiced = Assert.Single(issued.Results);
        Assert.Equal("Invoiced", invoiced.Status);
        Assert.Equal(orderId, invoiced.OrderId);
        var replay = await InvoiceAsync(client, request, key);
        Assert.True(replay.IsReplay);
        Assert.Equal(invoiced.DocumentId, Assert.Single(replay.Results).DocumentId);

        await using var verify = new SqlCommand("""
            SELECT receipt.Status, sale.ProcessingStatus,
              (SELECT COUNT(*) FROM dbo.DocumentProcessingPayloads WHERE BusinessId=@BusinessId
                 AND TRY_CONVERT(uniqueidentifier,JSON_VALUE(PayloadJson,N'$.sourceOrderId'))=@OrderId),
              (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks WHERE OrderId=@OrderId AND DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.SalesPayments WHERE DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@DocumentId AND MovementType=N'Sale')
            FROM dbo.OnlineSalesCheckoutReceipts receipt
            JOIN dbo.SalesDocuments sale ON sale.DocumentId=receipt.DocumentId
            WHERE receipt.SourceOrderId=@OrderId AND receipt.DocumentId=@DocumentId;
            """, connection);
        verify.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        verify.Parameters.AddWithValue("@OrderId", orderId);
        verify.Parameters.AddWithValue("@DocumentId", invoiced.DocumentId!.Value);
        await using var rows = await verify.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal("Completed", rows.GetString(0));
        Assert.Equal("Completed", rows.GetString(1));
        for (var column = 2; column <= 5; column++)
            Assert.Equal(1, rows.GetInt32(column));
        Assert.False(await rows.ReadAsync());
    }

    [Fact]
    public async Task Selected_orders_apply_multiple_configured_charges_to_each_invoice()
    {
        var userId = Guid.NewGuid();
        var firstOrderId = Guid.NewGuid();
        var secondOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, firstOrderId, secondOrderId);

        using var admin = fixture.CreateAdminClient(
            InvoiceChargePermissions.Read,
            InvoiceChargePermissions.Configure,
            ExpensePermissionCodes.Read,
            ExpensePermissionCodes.Configure,
            CatalogPermissionCodes.Update);
        var options = (await admin.GetFromJsonAsync<ExpenseWorkspaceOptions>(
            "/api/commerce/v1/expenses/options"))!;
        var conceptId = Guid.NewGuid();
        using (var conceptResponse = await admin.PutAsJsonAsync(
                   $"/api/commerce/v1/expenses/concepts/{conceptId}",
                   new SaveExpenseConceptRequest(
                       conceptId,
                       fixture.BusinessId,
                       "Domicilio lote de pedidos",
                       options.ExpenseAccounts.First().AccountId,
                       null, true)))
            conceptResponse.EnsureSuccessStatusCode();

        var chargeId = Guid.NewGuid();
        var chargeCode = $"BATCH-{chargeId:N}"[..32];
        using var taxResponse = await admin.PostAsJsonAsync(
            "/api/commerce/v1/tax-profiles",
            new SaveTaxProfileRequest(
                fixture.BusinessId,
                chargeCode,
                "Impuesto domicilio lote",
                0));
        taxResponse.EnsureSuccessStatusCode();
        var tax = (await taxResponse.Content.ReadFromJsonAsync<TaxProfileSummary>())!;
        using var chargeResponse = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/invoice-charges/{chargeId}",
            new SaveInvoiceChargeRequest(
                chargeId,
                0,
                chargeCode,
                "Domicilio lote de pedidos",
                true,
                0,
                "Fixed",
                5000,
                "Always",
                null,
                conceptId,
                tax.TaxProfileId,
                [],
                [fixture.SupplierId],
                tax.TaxProfileId));
        Assert.True(chargeResponse.IsSuccessStatusCode,
            await chargeResponse.Content.ReadAsStringAsync());
        var secondChargeId = Guid.NewGuid();
        var secondChargeCode = $"BATCH2-{secondChargeId:N}"[..32];
        using var secondChargeResponse = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/invoice-charges/{secondChargeId}",
            new SaveInvoiceChargeRequest(
                secondChargeId, 0, secondChargeCode, "Seguro lote de pedidos", true, 1,
                "Fixed", 2000, "Always", null, conceptId, tax.TaxProfileId, [],
                [fixture.SupplierId], tax.TaxProfileId));
        Assert.True(secondChargeResponse.IsSuccessStatusCode,
            await secondChargeResponse.Content.ReadAsStringAsync());

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [firstOrderId, secondOrderId],
            "Cash",
            null,
            Charges:
            [
                new OrderInvoiceChargeSelection(chargeId, 1, fixture.SupplierId),
                new OrderInvoiceChargeSelection(secondChargeId, 1, fixture.SupplierId)
            ]);

        fixture.PauseDocumentProcessing();
        try
        {
            var response = await InvoiceAsync(
                client,
                command,
                $"orders-with-charge-{Guid.NewGuid():N}");
            Assert.Equal("Completed", response.Status);
            Assert.Equal(2, response.CompletedCount);
            Assert.Equal(0, response.FailedCount);
            Assert.Equal(
                new decimal[] { 17000m, 27000m },
                response.Results.Select(result => result.Receipt!.PayableAmount).Order().ToArray());
            Assert.All(response.Results, result =>
            {
                var chargeLines = result.Receipt!.Lines.Where(line =>
                    string.Equals(line.ProductCode, chargeCode, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(line.ProductCode, secondChargeCode, StringComparison.OrdinalIgnoreCase)).ToArray();
                Assert.Equal(2, chargeLines.Length);
                Assert.Equal(7000m, chargeLines.Sum(line => line.Total));
                Assert.Equal(
                    result.Receipt.PayableAmount,
                    Assert.Single(result.Receipt.Payments).Amount);
            });

            var queued = fixture.DrainDocumentSignals();
            Assert.Equal(2, queued.Count);
            fixture.ResumeDocumentProcessing();
            foreach (var signal in queued)
                await fixture.DocumentSignals.PublishAsync(signal);

            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var verify = connection.CreateCommand();
            verify.CommandText = """
                SELECT COUNT(*),SUM(expense.GrossAmount),SUM(payable.OriginalAmount)
                FROM dbo.Expenses expense
                JOIN dbo.Payables payable
                  ON payable.SourceDocumentId=expense.ExpenseId
                 AND payable.SourceDocumentType=N'Expense'
                WHERE expense.SourceInvoiceId IN (@FirstDocumentId,@SecondDocumentId);
                """;
            verify.Parameters.AddWithValue("@FirstDocumentId", response.Results[0].DocumentId!.Value);
            verify.Parameters.AddWithValue("@SecondDocumentId", response.Results[1].DocumentId!.Value);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(4, reader.GetInt32(0));
            Assert.Equal(14000m, reader.GetDecimal(1));
            Assert.Equal(14000m, reader.GetDecimal(2));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            foreach (var signal in fixture.DrainDocumentSignals())
                await fixture.DocumentSignals.PublishAsync(signal);
        }
    }

    private async Task WarmCashInvoicePathAsync()
    {
        var userId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        var firstOrderId = Guid.NewGuid();
        var secondOrderId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, firstOrderId, secondOrderId);
        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [firstOrderId, secondOrderId],
            "Cash",
            null);

        fixture.PauseDocumentProcessing();
        try
        {
            var response = await InvoiceAsync(client, command, $"warm-cash-{Guid.NewGuid():N}");
            Assert.True(
                string.Equals("Completed", response.Status, StringComparison.Ordinal),
                $"Warm cash batch ended as {response.Status}: " +
                string.Join(" | ", response.Results.Select(result =>
                    $"{result.OrderNumber}: {result.Error ?? result.Status}")));
            Assert.Equal(2, response.CompletedCount);
            var queued = fixture.DrainDocumentSignals();
            Assert.Equal(2, queued.Count);
            fixture.ResumeDocumentProcessing();
            foreach (var signal in queued)
                await fixture.DocumentSignals.PublishAsync(signal);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
        }
    }

    [Fact]
    public async Task Sales_receipt_is_returned_with_order_emission_without_a_fiscal_lookup()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [orderId],
            "Cash",
            null,
            DocumentType: "SalesReceipt");

        fixture.PauseDocumentProcessing();
        try
        {
            var response = await InvoiceAsync(
                client,
                command,
                $"sales-receipt-{Guid.NewGuid():N}");
            var result = Assert.Single(response.Results);
            Assert.True(
                result.Receipt is not null,
                $"Order emission ended as {result.Status}: {result.Error ?? "no detail"}.");
            var receipt = Assert.IsType<Auraly.Contracts.Sales.OnlineSalesReceipt>(
                result.Receipt);

            Assert.Equal("Invoiced", result.Status);
            Assert.Equal("SalesReceipt", receipt.DocumentType);
            Assert.Equal(result.DocumentId, receipt.DocumentId);
            Assert.Null(receipt.Cufe);
            Assert.Null(receipt.QrPayload);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            foreach (var signal in fixture.DrainDocumentSignals())
                await fixture.DocumentSignals.PublishAsync(signal);
        }
    }

    [Fact]
    public async Task Sales_receipt_consumes_exact_PED_reservation_without_releasing_stock()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var exactReservation = connection.CreateCommand();
            exactReservation.CommandText = """
                UPDATE balance
                SET QuantityOnHand=1,InventoryValue=AverageUnitCost,
                    OriginContextId=NULL,OriginSnapshotSequence=NULL,
                    UpdatedAt=SYSDATETIMEOFFSET()
                FROM dbo.InventoryBalances balance
                JOIN dbo.Orders orders
                  ON orders.BusinessId=balance.BusinessId
                 AND orders.OrdersWarehouseId=balance.WarehouseId
                WHERE orders.OrderId=@OrderId
                  AND balance.ProductId=@ProductId;

                UPDATE dbo.InventoryBalances
                SET QuantityOnHand=0,InventoryValue=0,
                    OriginContextId=NULL,OriginSnapshotSequence=NULL,
                    UpdatedAt=SYSDATETIMEOFFSET()
                WHERE BusinessId=@BusinessId
                  AND WarehouseId=@WarehouseId
                  AND ProductId=@ProductId;
                """;
            exactReservation.Parameters.AddWithValue("@OrderId", orderId);
            exactReservation.Parameters.AddWithValue("@ProductId", fixture.ProductId);
            exactReservation.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            exactReservation.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            Assert.InRange(await exactReservation.ExecuteNonQueryAsync(), 1, 2);
        }

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [orderId],
            "Cash",
            null,
            DocumentType: "SalesReceipt");

        fixture.PauseDocumentProcessing();
        try
        {
            var response = await InvoiceAsync(
                client,
                command,
                $"exact-reservation-{Guid.NewGuid():N}");
            var result = Assert.Single(response.Results);

            Assert.Equal("Completed", response.Status);
            Assert.Equal(1, response.CompletedCount);
            Assert.Equal(0, response.FailedCount);
            Assert.Equal("Invoiced", result.Status);
            Assert.NotNull(result.DocumentId);
            Assert.Null(result.Error);

            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);

            await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
            await verifyConnection.OpenAsync();
            await using var verify = verifyConnection.CreateCommand();
            verify.CommandText = """
                SELECT
                  orders.ExternalStatus,
                  orders.ReleaseTransferId,
                  COALESCE(ordersBalance.QuantityOnHand,0),
                  COALESCE(salesBalance.QuantityOnHand,0),
                  (SELECT COUNT(*) FROM dbo.OrderInvoiceLinks link
                   WHERE link.OrderId=@OrderId),
                  (SELECT COUNT(*) FROM dbo.InventoryMovements movement
                   WHERE movement.DocumentId=@DocumentId
                     AND movement.WarehouseId=orders.OrdersWarehouseId
                     AND movement.MovementType=N'Sale'),
                  (SELECT COUNT(*) FROM dbo.InventoryMovements movement
                   WHERE movement.DocumentType=N'WarehouseTransfer'
                     AND movement.DocumentId=orders.ReleaseTransferId)
                FROM dbo.Orders orders
                LEFT JOIN dbo.InventoryBalances ordersBalance
                  ON ordersBalance.BusinessId=orders.BusinessId
                 AND ordersBalance.WarehouseId=orders.OrdersWarehouseId
                 AND ordersBalance.ProductId=@ProductId
                LEFT JOIN dbo.InventoryBalances salesBalance
                  ON salesBalance.BusinessId=orders.BusinessId
                 AND salesBalance.WarehouseId=@WarehouseId
                 AND salesBalance.ProductId=@ProductId
                WHERE orders.OrderId=@OrderId;
                """;
            verify.Parameters.AddWithValue("@OrderId", orderId);
            verify.Parameters.AddWithValue("@DocumentId", result.DocumentId!.Value);
            verify.Parameters.AddWithValue("@ProductId", fixture.ProductId);
            verify.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("InventoryConsumedByInvoice", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.Equal(0m, reader.GetDecimal(2));
            Assert.Equal(0m, reader.GetDecimal(3));
            Assert.Equal(1, reader.GetInt32(4));
            Assert.Equal(1, reader.GetInt32(5));
            Assert.Equal(0, reader.GetInt32(6));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            foreach (var signal in fixture.DrainDocumentSignals())
                await fixture.DocumentSignals.PublishAsync(signal);
            await using var restoreConnection = new SqlConnection(fixture.ConnectionString);
            await restoreConnection.OpenAsync();
            await using var restore = restoreConnection.CreateCommand();
            restore.CommandText = """
                UPDATE dbo.InventoryBalances
                SET QuantityOnHand=100,AverageUnitCost=5000,InventoryValue=500000,
                    OriginContextId=NULL,OriginSnapshotSequence=NULL,
                    UpdatedAt=SYSDATETIMEOFFSET()
                WHERE BusinessId=@BusinessId
                  AND WarehouseId=@WarehouseId
                  AND ProductId=@ProductId;
                """;
            restore.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            restore.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            restore.Parameters.AddWithValue("@ProductId", fixture.ProductId);
            await restore.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Credit_order_with_customer_site_is_invoiced_without_server_error()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var partySiteId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seedCredit = connection.CreateCommand();
            seedCredit.CommandText = """
                DECLARE @CountryId UNIQUEIDENTIFIER,
                        @DivisionId UNIQUEIDENTIFIER,
                        @CityId UNIQUEIDENTIFIER;
                SELECT TOP(1)
                  @CountryId=country.CountryId,
                  @DivisionId=division.AdministrativeDivisionId,
                  @CityId=city.CityId
                FROM dbo.Cities city
                JOIN dbo.AdministrativeDivisions division
                  ON division.AdministrativeDivisionId=city.AdministrativeDivisionId
                JOIN dbo.Countries country ON country.CountryId=division.CountryId
                WHERE city.IsActive=1 AND division.IsActive=1 AND country.IsActive=1;

                INSERT dbo.Parties(
                  PartyId,TenantId,PartyType,IdentificationCountryId,
                  IdentificationTypeCode,Identification,NormalizedIdentification,
                  DisplayName,LegalName,
                  CompletionStatus,IsActive,CreatedBy,CreatedAt)
                VALUES(
                  @PartyId,@TenantId,N'Organization',@CountryId,
                  N'31',N'900123456',N'900123456',
                  N'Cliente crédito lote',
                  N'Cliente crédito lote',N'Complete',1,@UserId,SYSDATETIMEOFFSET());

                INSERT dbo.Customers(
                  CustomerId,PartyId,TenantId,RequiresElectronicInvoice,
                  IsActive,CreatedBy,CreatedAt)
                VALUES(@CustomerId,@PartyId,@TenantId,1,1,@UserId,SYSDATETIMEOFFSET());

                INSERT dbo.PartySites(
                  PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,
                  CityId,AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
                VALUES(
                  @PartySiteId,@PartyId,N'PRINCIPAL',N'Sede principal',@CountryId,
                  @DivisionId,@CityId,N'Calle 1',1,1,@UserId,SYSDATETIMEOFFSET());

                INSERT dbo.CustomerCreditProfiles(
                  CustomerId,BusinessId,CreditLimit,DefaultDueDays,IsCreditEnabled,
                  UpdatedByUserId,UpdatedAt)
                VALUES(@CustomerId,@BusinessId,1000000,30,1,@UserId,SYSDATETIMEOFFSET());

                -- Simula un pedido existente cuyo encabezado quedó un centavo
                -- por debajo de la suma canónica de sus líneas.
                UPDATE dbo.Orders
                SET CustomerId=@CustomerId,PartySiteId=@PartySiteId,
                    CustomerNameSnapshot=N'Cliente crédito lote',
                    Subtotal=5908.89,Total=5908.89
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId;

                UPDATE dbo.OrderItems
                SET Quantity=.5,UnitPrice=11817.83,DiscountAmount=.01,LineTotal=5908.90
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
                """;
            seedCredit.Parameters.AddWithValue("@PartyId", partyId);
            seedCredit.Parameters.AddWithValue("@CustomerId", customerId);
            seedCredit.Parameters.AddWithValue("@PartySiteId", partySiteId);
            seedCredit.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            seedCredit.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seedCredit.Parameters.AddWithValue("@UserId", userId);
            seedCredit.Parameters.AddWithValue("@OrderId", orderId);
            await seedCredit.ExecuteNonQueryAsync();
        }

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [orderId],
            "Credit",
            null);

        // A receipt must never be silently promoted to an electronic invoice.
        var rejectedReceipt = await InvoiceAsync(client, command with { DocumentType = PosSaleDocumentTypes.Receipt },
            $"required-invoice-{Guid.NewGuid():N}");
        var rejectedDocument = Assert.Single(rejectedReceipt.Results);
        Assert.Equal("Failed", rejectedDocument.Status); Assert.Null(rejectedDocument.DocumentId);
        Assert.Contains("requiere factura electrónica", rejectedDocument.Error);

        fixture.PauseDocumentProcessing();
        try
        {
            var response = await InvoiceAsync(
                client,
                command,
                $"credit-order-{Guid.NewGuid():N}");
            Assert.Equal("Completed", response.Status);
            Assert.Equal(1, response.CompletedCount);
            Assert.Equal(0, response.FailedCount);
            Assert.Null(response.CreditValidationIssues);
            var result = Assert.Single(response.Results);
            Assert.Equal("Invoiced", result.Status);
            Assert.NotNull(result.DocumentId);

            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);

            await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
            await verifyConnection.OpenAsync();
            await using var verify = verifyConnection.CreateCommand();
            verify.CommandText = """
                SELECT document.CreditAmount,document.PayableAmount,document.CustomerPartySiteId,
                       receivable.PartySiteId,receivable.OutstandingAmount
                FROM dbo.SalesDocuments document
                JOIN dbo.Receivables receivable
                  ON receivable.SourceDocumentId=document.DocumentId
                WHERE document.DocumentId=@DocumentId;
                """;
            verify.Parameters.AddWithValue("@DocumentId", result.DocumentId.Value);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(5900m, reader.GetDecimal(0));
            Assert.Equal(5900m, reader.GetDecimal(1));
            Assert.Equal(partySiteId, reader.GetGuid(2));
            Assert.Equal(partySiteId, reader.GetGuid(3));
            Assert.Equal(5900m, reader.GetDecimal(4));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            foreach (var signal in fixture.DrainDocumentSignals())
                await fixture.DocumentSignals.PublishAsync(signal);
        }
    }

    [Fact]
    public async Task Invalid_order_in_a_batch_is_terminal_and_replays_without_a_stale_lease()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE dbo.Orders
                SET CustomAttributesJson=CONCAT(
                    N'{"WarehouseId":"',CONVERT(nvarchar(36),NEWID()),N'"}')
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
                """;
            command.Parameters.AddWithValue("@OrderId", orderId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var commandRequest = new InvoiceOrdersRequest(
            workSessionId, fixture.WarehouseId, userId,
            [orderId], "Cash", null);
        var idempotencyKey = $"invalid-order-{Guid.NewGuid():N}";

        var first = await InvoiceAsync(client, commandRequest, idempotencyKey);
        var replay = await InvoiceAsync(client, commandRequest, idempotencyKey);

        Assert.Equal("Failed", first.Status);
        Assert.Equal(0, first.CompletedCount);
        Assert.Equal(1, first.FailedCount);
        Assert.False(first.IsReplay);
        var failedResult = Assert.Single(first.Results);
        Assert.Equal("Failed", failedResult.Status);
        Assert.Equal("PED-LOTE-01", failedResult.OrderNumber);
        Assert.False(string.IsNullOrWhiteSpace(failedResult.Error));
        Assert.True(replay.IsReplay);
        Assert.Equal(first.OperationId, replay.OperationId);

        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT Status,CompletedAt
            FROM dbo.OrderInvoiceBatchReceipts
            WHERE OperationId=@OperationId AND BusinessId=@BusinessId;
            """;
        verify.Parameters.AddWithValue("@OperationId", first.OperationId);
        verify.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Failed", reader.GetString(0));
        Assert.False(reader.IsDBNull(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_order_emission_retries_in_the_next_processable_sequence(
        bool cursorAlreadyAdvanced)
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Invoice);
        var command = new InvoiceOrdersRequest(
            workSessionId,
            fixture.WarehouseId,
            userId,
            [orderId],
            "Cash",
            null);

        fixture.PauseDocumentProcessing();
        try
        {
            var invoice = await InvoiceAsync(
                client,
                command,
                $"retry-source-{Guid.NewGuid():N}");
            var originalSignal = Assert.Single(fixture.DrainDocumentSignals());
            var documentId = Assert.Single(invoice.Results).DocumentId!.Value;
            Assert.Equal(documentId, originalSignal.DocumentId);

            long originalSequence;
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var fail = connection.CreateCommand();
                fail.CommandText = """
                    UPDATE dbo.DocumentProcessingJobs
                    SET Status=CASE WHEN @CursorAlreadyAdvanced=1 THEN N'Pending' ELSE N'DeadLettered' END,
                        AttemptCount=5,LastError=N'forced regression failure'
                    WHERE DocumentId=@DocumentId;
                    IF @CursorAlreadyAdvanced=1
                      UPDATE dbo.BusinessProcessingCursors
                      SET LastCompletedSequence=(
                            SELECT ProcessingSequence FROM dbo.DocumentProcessingJobs
                            WHERE DocumentId=@DocumentId),
                          LastAssignedSequence=CASE
                            WHEN LastAssignedSequence<(
                              SELECT ProcessingSequence FROM dbo.DocumentProcessingJobs
                              WHERE DocumentId=@DocumentId)
                            THEN (SELECT ProcessingSequence FROM dbo.DocumentProcessingJobs
                                  WHERE DocumentId=@DocumentId)
                            ELSE LastAssignedSequence END
                      WHERE BusinessId=@BusinessId;
                    SELECT ProcessingSequence FROM dbo.DocumentProcessingJobs
                    WHERE DocumentId=@DocumentId;
                    """;
                fail.Parameters.AddWithValue("@DocumentId", documentId);
                fail.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                fail.Parameters.AddWithValue("@CursorAlreadyAdvanced", cursorAlreadyAdvanced);
                originalSequence = Convert.ToInt64(await fail.ExecuteScalarAsync());
            }

            using var response = await client.PostAsync(
                $"/api/commerce/v1/orders/{orderId:D}/emission/retry",
                content: null);
            response.EnsureSuccessStatusCode();
            var retry = await response.Content.ReadFromJsonAsync<OrderEmissionRetry>();
            Assert.NotNull(retry);
            Assert.Equal(documentId, retry.DocumentId);

            var retrySignal = Assert.Single(fixture.DrainDocumentSignals());
            Assert.Equal(originalSignal.MovementId, retrySignal.MovementId);
            Assert.Equal(originalSignal.DocumentId, retrySignal.DocumentId);

            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var verify = connection.CreateCommand();
                verify.CommandText = """
                    SELECT ProcessingSequence,Status,AttemptCount,LastError
                    FROM dbo.DocumentProcessingJobs WHERE DocumentId=@DocumentId;
                    """;
                verify.Parameters.AddWithValue("@DocumentId", documentId);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(
                    cursorAlreadyAdvanced ? originalSequence + 1 : originalSequence,
                    reader.GetInt64(0));
                Assert.Equal("Pending", reader.GetString(1));
                Assert.Equal(0, reader.GetInt32(2));
                Assert.True(reader.IsDBNull(3));
            }

            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(retrySignal);

            var completed = await client.GetFromJsonAsync<OrderDetail>(
                $"/api/commerce/v1/orders/{orderId:D}");
            Assert.NotNull(completed);
            Assert.Equal("Invoiced", completed.Status);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
        }
    }

    [Fact]
    public async Task Invoice_batch_requires_explicit_invoice_permission()
    {
        var userId = Guid.NewGuid();
        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/commerce/v1/orders/invoice")
        {
            Content = JsonContent.Create(new InvoiceOrdersRequest(
                Guid.NewGuid(),
                fixture.WarehouseId,
                userId,
                [Guid.NewGuid()],
                "Cash",
                null))
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request);
        Assert.Equal(
            System.Net.HttpStatusCode.Forbidden,
            response.StatusCode);
    }

    private static async Task<InvoiceOrdersResponse> InvoiceAsync(
        HttpClient client,
        InvoiceOrdersRequest command,
        string idempotencyKey)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/commerce/v1/orders/invoice")
        {
            Content = JsonContent.Create(command)
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException(
                $"Order invoicing returned {(int)response.StatusCode}: {body}");
        }
        return await response.Content.ReadFromJsonAsync<InvoiceOrdersResponse>()
            ?? throw new InvalidOperationException("Empty batch response.");
    }

    [Fact]
    public async Task Fiscal_conflict_releases_order_and_discards_issuing_draft()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var otherOrderId = Guid.NewGuid();
        var workSessionId = Guid.NewGuid();
        var draftId = Guid.NewGuid();
        var nextDraftId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        await SeedAsync(userId, workSessionId, orderId, otherOrderId);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT dbo.SalesDrafts(
                  SalesDraftId,BusinessId,WarehouseId,WorkSessionId,UserId,Status,Version,
                  SourceOrderId,CreatedAt,UpdatedAt)
                VALUES
                  (@DraftId,@BusinessId,@WarehouseId,@WorkSessionId,@UserId,N'Issuing',3,
                   @OrderId,SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET()),
                  (@NextDraftId,@BusinessId,@WarehouseId,@WorkSessionId,@UserId,N'Active',1,
                   NULL,SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());

                INSERT dbo.OrderClaims(
                  OrderClaimId,BusinessId,WarehouseId,OrderId,WorkSessionId,UserId,
                  ClaimedAt,ExpiresAt)
                VALUES(NEWID(),@BusinessId,@WarehouseId,@OrderId,@WorkSessionId,@UserId,
                       SYSDATETIMEOFFSET(),DATEADD(minute,10,SYSDATETIMEOFFSET()));

                INSERT dbo.OnlineSalesCheckoutReceipts(
                  OnlineSalesCheckoutReceiptId,BusinessId,SalesDraftId,NextSalesDraftId,
                  IdempotencyKey,RequestHash,DocumentId,PayloadJson,Status,CreatedAt)
                VALUES(NEWID(),@BusinessId,@DraftId,@NextDraftId,
                       @Key,REPLICATE('0',64),@DocumentId,N'{}',N'Prepared',SYSDATETIMEOFFSET());
                """;
            seed.Parameters.AddWithValue("@DraftId", draftId);
            seed.Parameters.AddWithValue("@NextDraftId", nextDraftId);
            seed.Parameters.AddWithValue("@DocumentId", documentId);
            seed.Parameters.AddWithValue("@OrderId", orderId);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            seed.Parameters.AddWithValue("@WorkSessionId", workSessionId);
            seed.Parameters.AddWithValue("@UserId", userId);
            seed.Parameters.AddWithValue("@Key", $"fiscal-conflict-{Guid.NewGuid():N}");
            await seed.ExecuteNonQueryAsync();
        }

        using (var scope = fixture.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IOnlineSalesCheckoutStore>();
            await store.MarkResultAsync(
                new OnlineSalesUserIdentity(userId, fixture.TenantId, new HashSet<string>()),
                draftId,
                documentId,
                "FiscalConflict",
                CancellationToken.None);
        }

        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT draft.Status,draft.SourceOrderId,draft.DeletedAt,receipt.Status,claim.ReleasedAt,
                   nextDraft.Status
            FROM dbo.SalesDrafts draft
            JOIN dbo.OnlineSalesCheckoutReceipts receipt ON receipt.SalesDraftId=draft.SalesDraftId
            JOIN dbo.OrderClaims claim ON claim.OrderId=@OrderId
            JOIN dbo.SalesDrafts nextDraft ON nextDraft.SalesDraftId=receipt.NextSalesDraftId
            WHERE draft.SalesDraftId=@DraftId;
            """;
        verify.Parameters.AddWithValue("@OrderId", orderId);
        verify.Parameters.AddWithValue("@DraftId", draftId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Deleted", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));
        Assert.False(reader.IsDBNull(2));
        Assert.Equal("FiscalConflict", reader.GetString(3));
        Assert.False(reader.IsDBNull(4));
        Assert.Equal("Active", reader.GetString(5));
    }

    private Task SeedAsync(Guid userId, Guid workSessionId, Guid firstOrderId, Guid secondOrderId) =>
        fixture.SeedConfirmedOrdersForInvoiceAsync(userId, workSessionId, firstOrderId, secondOrderId);
}
