using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Contracts.Catalog;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PaymentMethodCatalogTests(ServerSliceFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Legacy_bank_catalog_bootstraps_the_explicit_transfer_binding_once_without_money_effects()
    {
        using var client=fixture.CreateAdminClient(AccountingPermissionCodes.Read,AccountingPermissionCodes.Configure,CatalogPermissionCodes.Read,CatalogPermissionCodes.Update);
        var types=(await client.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/bank-account-type"))!;
        var bankId=Guid.NewGuid();
        using(var response=await client.PutAsJsonAsync($"/api/commerce/v1/accounting/bank-accounts/{bankId}",
            new SaveBankAccountRequest(bankId,null,types.Single(row=>row.Code=="Checking").Id,"Banco histórico explícito",bankId.ToString("N"),"Cuenta histórica",false,true,null)))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        var account=await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture,client,"1196","Asset","Bank","Debit",bankId);
        await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();
        await using var counts=new SqlCommand("""
            SELECT (SELECT COUNT_BIG(*) FROM dbo.AccountingEntries),
              (SELECT COUNT_BIG(*) FROM dbo.AccountingEntryLines),
              (SELECT COUNT_BIG(*) FROM dbo.CustomerPayments),(SELECT COUNT_BIG(*) FROM dbo.SupplierPayments);
            """,connection);
        async Task<long[]> ReadCounts()
        {
            await using var reader=await counts.ExecuteReaderAsync();await reader.ReadAsync();
            return Enumerable.Range(0,reader.FieldCount).Select(reader.GetInt64).ToArray();
        }
        var before=await ReadCounts();
        for(var pass=0;pass<2;pass++)
        {
            await fixture.ApplyMigrationAsync("20261109_PaymentMethodCatalog.sql",connection);
            await using var check=new SqlCommand("""
                SELECT form.BankAccountId,form.IsActive,form.UseForSales,form.UseForReceipts,form.UseForSupplierPayments
                FROM reference.PaymentMethods form JOIN reference.Options type ON type.OptionId=form.PaymentTypeId
                WHERE form.TenantId=@Tenant AND form.AccountId=@Account AND type.Code=N'Transfer';
                """,connection);
            check.Parameters.AddWithValue("@Tenant",fixture.TenantId);check.Parameters.AddWithValue("@Account",account.AccountId);
            await using var reader=await check.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());
            Assert.Equal(bankId,reader.GetGuid(0));for(var field=1;field<5;field++)Assert.True(reader.GetBoolean(field));
            Assert.False(await reader.ReadAsync());
        }
        Assert.Equal(before,await ReadCounts());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retiring_the_old_collection_type_preserves_history_and_is_replay_safe(bool unfinishedSale)
    {
        var sale=fixture.CreateUniqueValidRequest();
        using(var message=fixture.CreateUploadMessage(sale))
        using(var accepted=await fixture.CreateClient().SendAsync(message))
            Assert.True(accepted.IsSuccessStatusCode,await accepted.Content.ReadAsStringAsync());
        await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync();
        var formId=Guid.NewGuid();
        await using(var arrange=new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM reference.Options WHERE CatalogCode=N'payment-method' AND Code=N'PendingCollection')
              INSERT reference.Options(OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
              VALUES(NEWID(),N'payment-method',N'PendingCollection',N'Por recaudar',0,60,SYSUTCDATETIME(),SYSUTCDATETIME());
            INSERT reference.PaymentMethods(TenantId,PaymentMethodId,Code,Name,PaymentTypeId,AccountId,
              UseForSales,UseForReceipts,UseForSupplierPayments,UseForPayroll,UseForVouchers,IsActive,SortOrder,Version,CreatedAt,UpdatedAt)
            SELECT @Tenant,@Form,CONVERT(nvarchar(36),@Form),N'Forma histórica',type.OptionId,account.AccountId,1,0,0,0,0,1,10,3,SYSUTCDATETIME(),SYSUTCDATETIME()
            FROM reference.Options type CROSS APPLY(SELECT TOP(1) AccountId FROM dbo.AccountingAccounts
              WHERE TenantId=@Tenant AND FinancialFunction=N'Cash' ORDER BY AccountId) account
            WHERE type.CatalogCode=N'payment-method' AND type.Code=N'PendingCollection';
            UPDATE dbo.SalesPayments SET MethodCode=N'PendingCollection' WHERE DocumentId=@Sale;
            IF @Unfinished=1 UPDATE dbo.AccountingPostingJobs SET Status=N'AccountingPendingConfiguration'
              WHERE SourceDocumentId=@Sale AND SourceDocumentType=N'SalesInvoice';
            SELECT COUNT(*) FROM dbo.PosSynchronizationOutboxMessages outbox JOIN dbo.Businesses business ON business.BusinessId=outbox.BusinessId
              WHERE business.TenantId=@Tenant AND outbox.Stream=N'Configuration';
            """,connection,transaction))
        {
            arrange.Parameters.AddWithValue("@Tenant",fixture.TenantId);arrange.Parameters.AddWithValue("@Form",formId);
            arrange.Parameters.AddWithValue("@Sale",sale.DocumentId);arrange.Parameters.AddWithValue("@Unfinished",unfinishedSale);
            var before=Convert.ToInt32(await arrange.ExecuteScalarAsync());
            var migration=await File.ReadAllTextAsync(Path.Combine(ServerSliceFixture.FindRepositoryRoot(),"database","Auraly.Database",
                "Scripts","Migrations","20261123_RetirePendingCollection.sql"));
            var preflight=await File.ReadAllTextAsync(Path.Combine(ServerSliceFixture.FindRepositoryRoot(),"database","Auraly.Database",
                "Scripts","Migrations","20261123_PreflightRetirePendingCollection.sql"));
            migration=migration.Replace(@":r .\20261123_PreflightRetirePendingCollection.sql",preflight,StringComparison.Ordinal);
            migration=System.Text.RegularExpressions.Regex.Replace(migration,@"(?im)^\s*GO\s*$",string.Empty);
            if(unfinishedSale)
            {
                await using var blocked=new SqlCommand(migration,connection,transaction);
                var error=await Assert.ThrowsAsync<SqlException>(async()=>{await blocked.ExecuteNonQueryAsync();});
                Assert.Equal(51923,error.Number);
            }
            else
            {
                for(var replay=0;replay<2;replay++)
                {
                    await using var apply=new SqlCommand(migration,connection,transaction);await apply.ExecuteNonQueryAsync();
                }
                await using var verify=new SqlCommand("""
                    SELECT IsActive,Version FROM reference.PaymentMethods WHERE PaymentMethodId=@Form;
                    SELECT COUNT(*) FROM dbo.PosSynchronizationOutboxMessages outbox JOIN dbo.Businesses business ON business.BusinessId=outbox.BusinessId
                      WHERE business.TenantId=@Tenant AND outbox.Stream=N'Configuration';
                    SELECT COUNT(*) FROM dbo.Businesses WHERE TenantId=@Tenant;
                    SELECT COUNT(*) FROM dbo.SalesPayments WHERE DocumentId=@Sale AND MethodCode=N'PendingCollection';
                    SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Sale;
                    SELECT COUNT(*) FROM dbo.AccountingEntries WHERE SourceDocumentId=@Sale;
                    """,connection,transaction);
                verify.Parameters.AddWithValue("@Tenant",fixture.TenantId);verify.Parameters.AddWithValue("@Form",formId);verify.Parameters.AddWithValue("@Sale",sale.DocumentId);
                await using var reader=await verify.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.False(reader.GetBoolean(0));Assert.Equal(4,reader.GetInt32(1));
                await reader.NextResultAsync();Assert.True(await reader.ReadAsync());var notifications=reader.GetInt32(0)-before;
                await reader.NextResultAsync();Assert.True(await reader.ReadAsync());Assert.Equal(reader.GetInt32(0),notifications);
                foreach(var expected in new[]{1,1,1}){await reader.NextResultAsync();Assert.True(await reader.ReadAsync());Assert.Equal(expected,reader.GetInt32(0));}
            }
        }
        // A THROW with XACT_ABORT can abort the nested migration and the outer fixture.
        if(transaction.Connection is not null)await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reference_seed_preserves_historical_payment_identities_and_replays_without_collision(bool pendingAlreadyExists)
    {
        await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync();
        // Isolate the global catalog with its real PK/natural-key constraints.
        // Existing fixture forms and their foreign keys are never rewritten.
        await using(var catalog=new SqlCommand("""
            SELECT TOP(0) * INTO #ReferenceOptions FROM reference.Options;
            ALTER TABLE #ReferenceOptions ADD PRIMARY KEY(OptionId);
            CREATE UNIQUE INDEX UX_ReferenceSeedCatalogCode ON #ReferenceOptions(CatalogCode,Code);
            """,connection,transaction))
            await catalog.ExecuteNonQueryAsync();
        await using(var setup=new SqlCommand("""
            INSERT #ReferenceOptions(OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
            VALUES('10000000-0000-0000-0000-000000000006',N'payment-method',N'BankTransfer',N'Transferencia bancaria',0,60,SYSUTCDATETIME(),SYSUTCDATETIME()),
              ('10000000-0000-0000-0000-000000000007',N'payment-method',N'Deposit',N'Consignación',0,70,SYSUTCDATETIME(),SYSUTCDATETIME());
            IF @Existing=1
              INSERT #ReferenceOptions(OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
              VALUES(@Pending,N'payment-method',N'PendingCollection',N'Por recaudar',1,60,SYSUTCDATETIME(),SYSUTCDATETIME());
            """,connection,transaction))
        {
            setup.Parameters.AddWithValue("@Existing",pendingAlreadyExists);
            setup.Parameters.AddWithValue("@Pending",Guid.Parse("3f8a7b01-769f-493f-a4ca-4c7c76e523bc"));
            await setup.ExecuteNonQueryAsync();
        }
        var seed=await File.ReadAllTextAsync(Path.Combine(ServerSliceFixture.FindRepositoryRoot(),
            "database","Auraly.Database","Scripts","Seeds","SeedReferenceOptions.sql"));
        seed=seed.Replace("[reference].[Options]","#ReferenceOptions",StringComparison.Ordinal)
            .Replace("reference.Options","#ReferenceOptions",StringComparison.Ordinal);
        for(var pass=0;pass<2;pass++)
        {
            await using var apply=new SqlCommand(seed,connection,transaction);
            await apply.ExecuteNonQueryAsync();
        }
        await using var verify=new SqlCommand("""
            SELECT OptionId,Code,IsActive FROM #ReferenceOptions
            WHERE CatalogCode=N'payment-method' AND Code IN(N'BankTransfer',N'Deposit',N'PendingCollection') ORDER BY Code;
            """,connection,transaction);
        await using(var reader=await verify.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());Assert.Equal(Guid.Parse("10000000-0000-0000-0000-000000000006"),reader.GetGuid(0));Assert.Equal("BankTransfer",reader.GetString(1));Assert.False(reader.GetBoolean(2));
            Assert.True(await reader.ReadAsync());Assert.Equal(Guid.Parse("10000000-0000-0000-0000-000000000007"),reader.GetGuid(0));Assert.Equal("Deposit",reader.GetString(1));Assert.False(reader.GetBoolean(2));
            if (pendingAlreadyExists)
            {
                Assert.True(await reader.ReadAsync());Assert.Equal(Guid.Parse("3f8a7b01-769f-493f-a4ca-4c7c76e523bc"),reader.GetGuid(0));Assert.Equal("PendingCollection",reader.GetString(1));Assert.False(reader.GetBoolean(2));
            }
            Assert.False(await reader.ReadAsync());
        }
        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(50)]
    public async Task Saving_a_shared_form_atomically_notifies_its_sites_without_extra_reads(int siteCount)
    {
        var tenant = Guid.NewGuid(); var foreign = Guid.NewGuid(); var account = Guid.NewGuid();
        var sites = Enumerable.Range(0, siteCount).Select(_ => Guid.NewGuid()).ToArray();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var setup = new SqlCommand("""
            INSERT dbo.Tenants(TenantId,Name,Email) VALUES(@Tenant,N'Catálogo compartido',CONCAT(@Tenant,N'@example.test')),
              (@Foreign,N'Otro tenant',CONCAT(@Foreign,N'@example.test'));
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
              SELECT Id,@Tenant,N'Sede de prueba',N'',N'',N'',N'',N'' FROM OPENJSON(@Sites) WITH(Id uniqueidentifier '$');
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
              VALUES(NEWID(),@Foreign,N'Sede ajena',N'',N'',N'',N'',N'');
            INSERT dbo.AccountingAccounts(AccountId,TenantId,Code,Name,AccountType,AllowsPosting,RequiresParty,
              IsActive,CreatedAt,FinancialFunction,BalanceSide)
              VALUES(@Account,@Tenant,N'110501',N'Caja de prueba',N'Asset',1,0,1,SYSUTCDATETIME(),N'Cash',N'Debit');
            SELECT OptionId FROM reference.Options WHERE CatalogCode=N'payment-method' AND Code=N'Cash';
            """, connection);
        setup.Parameters.AddWithValue("@Tenant", tenant); setup.Parameters.AddWithValue("@Foreign", foreign);
        setup.Parameters.AddWithValue("@Sites", JsonSerializer.Serialize(sites)); setup.Parameters.AddWithValue("@Account", account);
        var type = (Guid)(await setup.ExecuteScalarAsync())!;
        using var scope = fixture.CreateScope();
        var signals = new CatalogDispatchRecorder();
        var store = new SqlPaymentMethodStore(scope.ServiceProvider.GetRequiredService<SqlServerConnectionFactory>(), signals);
        var user = new CatalogUserIdentity(fixture.UserId, tenant, sites[0], new HashSet<string> { CatalogPermissionCodes.Update });
        var request = new SavePaymentMethodRequest(Guid.NewGuid(), "CASH", "Caja compartida", type, account,
            true, true, true, true, true, 10);
        PaymentMethodView saved;
        using (var commands = new InventoryBalanceProcessingTests.CommandCounter(connection.Database))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            saved = await store.SaveAsync(user, request, CancellationToken.None);
            watch.Stop();
            output.WriteLine("Save tenant form for {0} sites: {1} SQL commands, {2:F1} ms",
                siteCount, commands.Count, watch.Elapsed.TotalMilliseconds);
            Assert.Equal(1, commands.Count);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        }
        Assert.Equal(sites.Order(), signals.Scopes.Select(value => value.Business).Order());
        Assert.All(signals.Scopes, value => Assert.Equal(tenant, value.Tenant));
        using (var commands = new InventoryBalanceProcessingTests.CommandCounter(connection.Database))
        {
            var snapshot = await store.GetSnapshotAsync(tenant, CancellationToken.None);
            Assert.Equal(PaymentMethodCatalogSnapshot.CurrentContractVersion, snapshot.ContractVersion);
            Assert.Equal(saved.PaymentMethodId, Assert.Single(snapshot.Forms).PaymentMethodId);
            Assert.Equal(1, commands.Count);
        }
        Assert.Empty((await store.GetSnapshotAsync(foreign, CancellationToken.None)).Forms);
        await store.SaveAsync(user, request with { IsActive = false, RowVersion = saved.RowVersion }, CancellationToken.None);
        Assert.Empty((await store.GetSnapshotAsync(tenant, CancellationToken.None)).Forms);
        await Assert.ThrowsAsync<Auraly.Application.Catalog.CatalogConflictException>(() =>
            store.SaveAsync(user, request with { RowVersion = saved.RowVersion }, CancellationToken.None));
        Assert.Equal(siteCount * 2, signals.Scopes.Count);
        await using var verify = new SqlCommand("""
            SELECT notice.BusinessId,COUNT(*),MIN(notice.AvailableThroughCursor),MAX(notice.AvailableThroughCursor)
            FROM dbo.PosSynchronizationOutboxMessages notice JOIN dbo.Businesses business ON business.BusinessId=notice.BusinessId
            WHERE business.TenantId IN(@Tenant,@Foreign) AND notice.Stream=N'Configuration'
            GROUP BY notice.BusinessId ORDER BY notice.BusinessId;
            """, connection);
        verify.Parameters.AddWithValue("@Tenant", tenant); verify.Parameters.AddWithValue("@Foreign", foreign);
        await using var reader = await verify.ExecuteReaderAsync();
        var notified = new List<Guid>();
        while (await reader.ReadAsync())
        {
            notified.Add(reader.GetGuid(0)); Assert.Equal(2, reader.GetInt32(1));
            Assert.Equal(1L, reader.GetInt64(2)); Assert.Equal(2L, reader.GetInt64(3));
        }
        Assert.Equal(sites.Order(), notified.Order());
    }

    private sealed class CatalogDispatchRecorder : IPosSynchronizationOutboxDispatcher
    {
        public List<(Guid Tenant, Guid Business)> Scopes { get; } = [];
        public Task DispatchPendingAsync(Guid tenantId, Guid businessId, CancellationToken cancellationToken = default)
        {
            Scopes.Add((tenantId, businessId));
            return Task.CompletedTask;
        }
        public Task DispatchTenantPendingAsync(Guid tenantId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The committed mutation already returned its affected sites.");
    }

    [Fact]
    public async Task An_unused_form_type_can_be_corrected_before_a_cached_sale_is_accepted()
    {
        using var client = fixture.CreateAdminClient(CatalogPermissionCodes.Read,CatalogPermissionCodes.Update,
            Auraly.Commerce.Accounting.Contracts.AccountingPermissionCodes.Read,
            Auraly.Commerce.Accounting.Contracts.AccountingPermissionCodes.Configure);
        var cash = await PortfolioOriginalAccountScenario.CreateCashAuxiliaryAsync(fixture,client);
        var credit = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture,client,"1396","Asset","Receivable","Debit");
        var types = (await client.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/payment-method"))!;
        var request = new SavePaymentMethodRequest(Guid.NewGuid(),$"UNUSED-{Guid.NewGuid():N}","Forma sin movimientos",
            types.Single(type => type.Code == "Cash").Id,cash.AccountId,true,false,false,false,true,10);
        using var created = await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}",request);
        Assert.True(created.IsSuccessStatusCode,await created.Content.ReadAsStringAsync());
        var form = (await created.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!.Method;
        using var changed = await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}",
            request with { PaymentTypeId = types.Single(type => type.Code == "Credit").Id,
                AccountId = credit.AccountId, RowVersion = form.RowVersion });
        Assert.True(changed.IsSuccessStatusCode,await changed.Content.ReadAsStringAsync());
        var result = (await changed.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!.Method;
        Assert.Equal("Credit",result.MethodCode);
        Assert.Equal(2,result.Version);

        // A device may still hold the old type before the server has seen its
        // first sale. Reject before acceptance, so an operator can correct the
        // unused form and retry the same issued source instead of stranding it.
        var sale = fixture.CreateValidRequest(9_411);
        sale = sale with { Payments = [new Auraly.Contracts.Sales.PosSalePaymentContract(1,"Cash",sale.CommercialSnapshot.PayableAmount,null,
            PaymentMethodId:form.PaymentMethodId,PaymentMethodVersion:form.Version,
            PaymentMethodCode:form.Code,PaymentMethodName:form.Name,AccountId:form.AccountId)] };
        using var device = fixture.CreateClient();
        using (var upload = fixture.CreateUploadMessage(sale))
        using (var response = await device.SendAsync(upload))
        {
            Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
            Assert.Contains("forma de pago de la venta",await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(0,await fixture.CountAsync("SalesDocuments",sale.DocumentId));
        Assert.Equal(0,await fixture.CountAsync("DocumentProcessingJobs",sale.DocumentId));
        using var restored = await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}",
            request with { RowVersion = result.RowVersion });
        Assert.True(restored.IsSuccessStatusCode,await restored.Content.ReadAsStringAsync());
        using (var upload = fixture.CreateUploadMessage(sale))
        using (var response = await device.SendAsync(upload))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        Assert.Equal(1,await fixture.CountAsync("SalesDocuments",sale.DocumentId));
    }

    [Theory]
    [InlineData("Cash", "Receivable")]
    [InlineData("Transfer", "Bank")]
    public async Task A_form_cannot_use_an_incompatible_or_unbacked_treasury_account(string methodCode, string function)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        var accountId = Guid.NewGuid();
        await using var command = new SqlCommand("""
            INSERT dbo.AccountingAccounts(AccountId,TenantId,Code,Name,AccountType,AllowsPosting,RequiresParty,
              IsActive,CreatedAt,FinancialFunction,BalanceSide)
            VALUES(@Id,@Tenant,@Code,N'Auxiliar sin capacidad de recaudo',N'Asset',1,1,1,SYSUTCDATETIME(),@Function,N'Debit');
            SELECT OptionId FROM reference.Options WHERE CatalogCode=N'payment-method' AND Code=@Method;
            """, connection);
        command.Parameters.AddWithValue("@Id", accountId);
        command.Parameters.AddWithValue("@Tenant", fixture.TenantId);
        command.Parameters.AddWithValue("@Code", $"INVALID-{Guid.NewGuid():N}"[..30]);
        command.Parameters.AddWithValue("@Function", function);
        command.Parameters.AddWithValue("@Method", methodCode);
        var typeId = (Guid)(await command.ExecuteScalarAsync())!;
        using var client = fixture.CreateAdminClient(CatalogPermissionCodes.Update);
        var request = new SavePaymentMethodRequest(Guid.NewGuid(), $"INVALID-{Guid.NewGuid():N}",
            "Forma inválida", typeId, accountId, false, true, false, false, true, 10);

        using var response = await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Reactivating_a_cash_form_requires_an_explicit_compatible_auxiliary()
    {
        var id = Guid.NewGuid();
        var account = Guid.NewGuid();
        var code = $"RET-{id:N}";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var setup = new SqlCommand("""
            INSERT dbo.AccountingAccounts(AccountId,TenantId,Code,Name,AccountType,AllowsPosting,RequiresParty,CreatedAt)
            VALUES(@Account,@Tenant,LEFT(@Code,32),N'Auxiliar anterior',N'Asset',1,0,SYSUTCDATETIME());
            INSERT reference.PaymentMethods(TenantId,PaymentMethodId,Code,Name,PaymentTypeId,AccountId,
                UseForSales,UseForReceipts,UseForSupplierPayments,UseForPayroll,IsActive,SortOrder,CreatedAt,UpdatedAt)
            SELECT @Tenant,@Id,@Code,N'Caja anterior',OptionId,@Account,1,1,0,0,1,10,SYSUTCDATETIME(),SYSUTCDATETIME()
            FROM reference.Options WHERE CatalogCode=N'payment-method' AND Code=N'Cash';
            """, connection);
        setup.Parameters.AddWithValue("@Tenant",fixture.TenantId);
        setup.Parameters.AddWithValue("@Id",id);
        setup.Parameters.AddWithValue("@Account",account);
        setup.Parameters.AddWithValue("@Code",code);
        await setup.ExecuteNonQueryAsync();
        using var client = fixture.CreateAdminClient(CatalogPermissionCodes.Update);
        var form = Assert.Single((await client.GetFromJsonAsync<PaymentMethodPage>($"/api/commerce/v1/payment-methods?search={code}"))!.Items);
        var request = new SavePaymentMethodRequest(id,code,form.Name,form.PaymentTypeId,account,true,true,false,false,false,10,RowVersion: form.RowVersion);
        var url = $"/api/commerce/v1/payment-methods/{id}";
        using var deactivated = await client.PutAsJsonAsync(url,request);
        Assert.True(deactivated.IsSuccessStatusCode, await deactivated.Content.ReadAsStringAsync());
        var updated = (await deactivated.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!.Method;
        Assert.False(updated.IsActive);
        Assert.True(updated.UseForReceipts);
        // A stale write keeps the account and form unchanged.
        using var stale = await client.PutAsJsonAsync(url,request with { IsActive=true });
        Assert.Equal(HttpStatusCode.Conflict,stale.StatusCode);
        await using var rolledBack = new SqlCommand("SELECT COUNT(*) FROM dbo.AccountingAccounts WHERE AccountId=@Id AND TenantId=@Tenant AND FinancialFunction IS NULL",connection);
        rolledBack.Parameters.AddWithValue("@Id",account);
        rolledBack.Parameters.AddWithValue("@Tenant",fixture.TenantId);
        Assert.Equal(1,await rolledBack.ExecuteScalarAsync());
        using var rejected = await client.PutAsJsonAsync(url,request with { IsActive=true,RowVersion=updated.RowVersion });
        Assert.Equal(HttpStatusCode.BadRequest,rejected.StatusCode);
        using var accountingClient = fixture.CreateAdminClient(AccountingPermissionCodes.Configure, AccountingPermissionCodes.Read);
        var cash = await PortfolioOriginalAccountScenario.CreateCashAuxiliaryAsync(fixture,accountingClient);
        using var activated = await client.PutAsJsonAsync(url,request with {
            IsActive=true,RowVersion=updated.RowVersion,AccountId=cash.AccountId });
        Assert.True(activated.IsSuccessStatusCode,await activated.Content.ReadAsStringAsync());
        await using var check = new SqlCommand("SELECT FinancialFunction FROM dbo.AccountingAccounts WHERE AccountId=@Account AND TenantId=@Tenant",connection);
        check.Parameters.AddWithValue("@Account",account);
        check.Parameters.AddWithValue("@Tenant",fixture.TenantId);
        Assert.Equal(DBNull.Value,await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Catalog_pages_and_concurrent_mutations_share_the_tenant_owner()
    {
        var accountId=Guid.NewGuid();
        var typeId=Guid.Empty;
        var code=$"PM-{Guid.NewGuid():N}"[..30];
        await using(var connection=new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command=new SqlCommand("""
                INSERT dbo.AccountingAccounts(AccountId,TenantId,Code,Name,AccountType,AllowsPosting,RequiresParty,
                  IsActive,CreatedAt,FinancialFunction,BalanceSide)
                VALUES(@Id,@Tenant,@Code,N'Caja de prueba de formas',N'Asset',1,0,1,SYSUTCDATETIME(),N'Cash',N'Debit');
                SELECT OptionId FROM reference.Options WHERE CatalogCode=N'payment-method' AND Code=N'Cash';
                """,connection);
            command.Parameters.AddWithValue("@Id",accountId);command.Parameters.AddWithValue("@Tenant",fixture.TenantId);
            command.Parameters.AddWithValue("@Code",code);
            typeId=(Guid)(await command.ExecuteScalarAsync())!;
        }
        using var client=fixture.CreateAdminClient(CatalogPermissionCodes.Read,CatalogPermissionCodes.Update);
        var request=new SavePaymentMethodRequest(Guid.NewGuid(),code,"Caja configurada",typeId,accountId,
            true,true,true,true,true,10);
        using var created=await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}?page=1&pageSize=1&search={code}",request);
        Assert.Equal(HttpStatusCode.OK,created.StatusCode);
        var first=(await created.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!;
        Assert.Single(first.Page.Items);Assert.Equal(1,first.Page.TotalCount);
        Assert.Equal(accountId,first.Method.AccountId);
        using var obsolete = await client.GetAsync("/api/commerce/v1/payment-methods/?usage=DisbursementAccounts");
        Assert.Equal(HttpStatusCode.BadRequest, obsolete.StatusCode);
        var excluded = (await client.GetFromJsonAsync<PaymentMethodPage>(
            $"/api/commerce/v1/payment-methods/?usage=Sales&excludeMethodCode=Cash&search={code}&pageSize=1"))!;
        Assert.Empty(excluded.Items); Assert.Equal(0, excluded.TotalCount);
        var included = (await client.GetFromJsonAsync<PaymentMethodPage>(
            $"/api/commerce/v1/payment-methods/?usage=Sales&excludeMethodCode=Credit&search={code}&pageSize=1"))!;
        Assert.Equal(first.Method.PaymentMethodId, Assert.Single(included.Items).PaymentMethodId);
        Assert.Equal(1, included.TotalCount);
        var changed=request with {Name="Caja renombrada",RowVersion=first.Method.RowVersion};
        using var updated=await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}?page=1&pageSize=1",changed);
        Assert.Equal(HttpStatusCode.OK,updated.StatusCode);
        var second=(await updated.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!;
        Assert.Equal(2,second.Method.Version);
        using var stale=await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}?page=1&pageSize=1",changed);
        Assert.Equal(HttpStatusCode.Conflict,stale.StatusCode);
        // Invalid page input must not mutate the head before returning an error.
        using var invalid=await client.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{request.PaymentMethodId}?page=0&pageSize=1",
            changed with {Name="No debe guardarse",RowVersion=second.Method.RowVersion});
        Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        await using var verification=new SqlConnection(fixture.ConnectionString);await verification.OpenAsync();
        await using var verify=new SqlCommand("""
            SELECT Name,Version FROM reference.PaymentMethods WHERE TenantId=@Tenant AND PaymentMethodId=@Id;
            """,verification);
        verify.Parameters.AddWithValue("@Tenant",fixture.TenantId);verify.Parameters.AddWithValue("@Id",request.PaymentMethodId);
        await using var reader=await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Caja renombrada",reader.GetString(0));Assert.Equal(2,reader.GetInt32(1));
    }
}
