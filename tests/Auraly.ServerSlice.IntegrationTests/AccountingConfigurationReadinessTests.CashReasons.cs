using System.Net;
using System.Net.Http.Json;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.WorkSessions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class AccountingConfigurationReadinessTests
{
    private const string CashReasonsPath = "/api/commerce/v1/work-sessions/cash-reasons";

    [Fact]
    public async Task Release_assigns_PUC_accounts_to_existing_reasons_without_replacing_configured_ones()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = new SqlCommand("""
            DECLARE @Now datetimeoffset=SYSUTCDATETIME();
            UPDATE dbo.AccountingConfigurationProfileAccounts SET AccountCode=N'42959774'
            WHERE Category=N'OtherIncome' AND ProfileCode IN (
                SELECT ProfileCode FROM dbo.AccountingConfigurationProfiles WHERE IsDefault=1 AND IsActive=1);
            UPDATE dbo.AccountingAccountMappings SET EffectiveTo=CONVERT(date,DATEADD(day,-1,@Now))
            WHERE TenantId=@Tenant AND Category=N'OtherIncome' AND EffectiveFrom<CONVERT(date,@Now)
              AND (EffectiveTo IS NULL OR EffectiveTo>=CONVERT(date,@Now));
            INSERT dbo.BusinessReasons(ReasonId,BusinessId,ReasonType,Code,Name,Direction,
                CounterpartAccountingCategory,CreatedAt,UpdatedAt)
            VALUES (@CashIn,@Business,N'CashIn',N'RC74-INC',N'Entrada anterior',N'In',NULL,@Now,@Now),
                   (@CashOut,@Business,N'CashOut',N'RC74-OUT',N'Salida anterior',N'Out',NULL,@Now,@Now),
                   (@Inherited,@Business,N'CashOut',N'RC74-PRESERVE',N'Gasto anterior',N'Out',N'OperatingExpense',@Now,@Now);
            SELECT COALESCE(MAX(AvailableThroughCursor),0) FROM dbo.PosSynchronizationOutboxMessages
            WHERE BusinessId=@Business AND Stream=N'Configuration';
            """, connection, transaction);
        var cashIn = Guid.NewGuid();
        var cashOut = Guid.NewGuid();
        var inherited = Guid.NewGuid();
        command.Parameters.AddWithValue("@Business", fixture.BusinessId);
        command.Parameters.AddWithValue("@Tenant", fixture.TenantId);
        command.Parameters.AddWithValue("@CashIn", cashIn);
        command.Parameters.AddWithValue("@CashOut", cashOut);
        command.Parameters.AddWithValue("@Inherited", inherited);
        var originalCursor = (long)(await command.ExecuteScalarAsync())!;

        await fixture.ApplyReleaseScriptAsync("0.1.1-rc74", "post.sql", connection, transaction);
        await fixture.ApplyReleaseScriptAsync("0.1.1-rc74", "post.sql", connection, transaction);

        command.CommandText = """
            SELECT reason.ReasonId,account.Code,reason.CounterpartAccountingCategory
            FROM dbo.BusinessReasons reason
            LEFT JOIN dbo.AccountingAccounts account ON account.AccountId=reason.CounterpartAccountId
            WHERE reason.ReasonId IN(@CashIn,@CashOut,@Inherited);
            SELECT COALESCE(MAX(AvailableThroughCursor),0) FROM dbo.PosSynchronizationOutboxMessages
            WHERE BusinessId=@Business AND Stream=N'Configuration';
            """;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            var results = new Dictionary<Guid, (string? Account, string? Category)>();
            while (await reader.ReadAsync())
                results.Add(reader.GetGuid(0), (reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2)));
            Assert.Equal(("42959774", null), results[cashIn]);
            Assert.Equal(("539595", null), results[cashOut]);
            Assert.Equal((null, "OperatingExpense"), results[inherited]);
            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            Assert.Equal(originalCursor + 1, reader.GetInt64(0));
        }
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Cash_reason_account_is_optional_until_accounting_requires_it()
    {
        using var scope = fixture.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAccountingStore>();
        var accounts = await store.ListAccountsAsync(User, default);
        var operatingExpense = Assert.Single(accounts, account => account.Code == "51959502");
        var cash = Assert.Single(accounts, account => account.Code == "110505");
        using var client = fixture.CreateAdminClient(WorkSessionPermissionCodes.ConfigureCashReasons,
            AccountingPermissionCodes.Activate, AccountingPermissionCodes.Read);
        var reasonId = Guid.NewGuid();
        var request = new UpsertCashMovementReasonRequest(reasonId, fixture.BusinessId,
            reasonId.ToString("N"), "Mensajería de caja de prueba", "Out", null, null, false, true);
        var path = $"{CashReasonsPath}/{reasonId:D}";
        var effectiveFrom = new DateOnly(2026, 8, 3);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        Assert.StartsWith("AuralyServerSlice_", connection.Database);
        await using var command = new SqlCommand("""
            UPDATE dbo.AccountingTenantSettings
            SET Status=N'Disabled',EffectiveFrom=NULL,ActivatedAt=NULL,ActivatedByUserId=NULL
            OUTPUT deleted.Status,deleted.EffectiveFrom,deleted.ActivatedAt,deleted.ActivatedByUserId
            WHERE TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        await using (var original = await command.ExecuteReaderAsync())
        {
            Assert.True(await original.ReadAsync());
            command.Parameters.AddWithValue("@PreviousStatus", original.GetValue(0));
            command.Parameters.AddWithValue("@PreviousEffectiveFrom", original.GetValue(1));
            command.Parameters.AddWithValue("@PreviousActivatedAt", original.GetValue(2));
            command.Parameters.AddWithValue("@PreviousActivatedBy", original.GetValue(3));
        }
        try
        {
            using var created = await client.PutAsJsonAsync(path, request);
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
            var unconfigured = (await created.Content.ReadFromJsonAsync<CashMovementReasonView>())!;
            Assert.False(unconfigured.IsAccountingConfigured);
            Assert.False(unconfigured.IsAccountingRequired);

            command.CommandText = "UPDATE dbo.AccountingTenantSettings SET Status=N'Configuring' WHERE TenantId=@TenantId;";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            using var beforeActivation = await client.PutAsJsonAsync(path, request);
            Assert.True(beforeActivation.IsSuccessStatusCode, await beforeActivation.Content.ReadAsStringAsync());
            Assert.False((await beforeActivation.Content.ReadFromJsonAsync<CashMovementReasonView>())!.IsAccountingRequired);

            var readiness = await store.GetReadinessAsync(User, effectiveFrom, null, default);
            Assert.Contains(readiness.BlockingIssues, issue => issue.Contains(request.Name, StringComparison.Ordinal));
            using var activation = await client.PostAsJsonAsync("/api/commerce/v1/accounting/activate",
                new ActivateAccountingRequest(effectiveFrom, "COP", "ZeroDeclared"));
            Assert.Equal(HttpStatusCode.Conflict, activation.StatusCode);
            Assert.Contains(request.Name, await activation.Content.ReadAsStringAsync());

            using var invalid = await client.PutAsJsonAsync(path, request with { CounterpartAccountId = cash.AccountId });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var saved = await client.PutAsJsonAsync(path, request with { CounterpartAccountId = operatingExpense.AccountId });
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            var configured = (await saved.Content.ReadFromJsonAsync<CashMovementReasonView>())!;
            Assert.Equal(operatingExpense.AccountId, configured.EffectiveAccountId);
            Assert.Equal(operatingExpense.Code, configured.AccountCode);
            Assert.DoesNotContain((await store.GetReadinessAsync(User, effectiveFrom, null, default)).BlockingIssues,
                issue => issue.Contains(request.Name, StringComparison.Ordinal));
        }
        finally
        {
            command.CommandText = """
                UPDATE dbo.AccountingTenantSettings SET Status=@PreviousStatus,EffectiveFrom=@PreviousEffectiveFrom,
                    ActivatedAt=@PreviousActivatedAt,ActivatedByUserId=@PreviousActivatedBy
                WHERE TenantId=@TenantId;
                """;
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        using var missing = await client.PutAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var disabled = await client.PutAsJsonAsync(path, request with { IsActive = false });
        Assert.True(disabled.IsSuccessStatusCode, await disabled.Content.ReadAsStringAsync());
        Assert.DoesNotContain((await store.GetReadinessAsync(User, effectiveFrom, null, default)).BlockingIssues,
            issue => issue.Contains(request.Name, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("In", "429595", 0, 1250.75)]
    [InlineData("Out", "51959502", 1250.75, 0)]
    public async Task Cash_movement_posts_the_selected_counterpart_once(string direction, string code, decimal debit, decimal credit)
    {
        var userId = await fixture.CreateWorkSessionUserAsync("puc-motivo-caja");
        using var client = fixture.CreateUserClient(userId, WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.ConfigureCashReasons, WorkSessionPermissionCodes.ManageCash, AccountingPermissionCodes.Read);
        var options = await client.GetFromJsonAsync<AccountingAccountOptionPage>(
            $"/api/commerce/v1/accounting/account-options?cashReasonOnly=true&search={code}");
        var account = Assert.Single(options!.Items, item => item.Code == code);
        var reasonId = Guid.NewGuid();
        using var reason = await client.PutAsJsonAsync($"{CashReasonsPath}/{reasonId:D}",
            new UpsertCashMovementReasonRequest(reasonId, fixture.BusinessId, reasonId.ToString("N"),
                $"Movimiento contable {direction}", direction, null, null, false, true, account.AccountId));
        Assert.True(reason.IsSuccessStatusCode, await reason.Content.ReadAsStringAsync());
        using var open = await client.PostAsJsonAsync("/api/commerce/v1/work-sessions/current",
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, OpeningCash: 5_000m));
        Assert.True(open.IsSuccessStatusCode, await open.Content.ReadAsStringAsync());
        var session = (await open.Content.ReadFromJsonAsync<WorkSessionView>())!;
        var documentId = Guid.NewGuid();
        var request = new ConfirmCashMovementRequest(documentId, fixture.BusinessId, session.WorkSessionId,
            reasonId, 1250.75m, DateTimeOffset.UtcNow, null, null, null);

        await SendAsync();
        var entry = (await client.GetFromJsonAsync<AccountingEntryView>(
            $"/api/commerce/v1/accounting/entries/by-document/{documentId:D}"))!;
        Assert.Equal(2, entry.Lines.Count);
        var counterpart = Assert.Single(entry.Lines, line => line.AccountCode == code);
        Assert.Equal(debit, counterpart.Debit);
        Assert.Equal(credit, counterpart.Credit);
        var cash = Assert.Single(entry.Lines, line => line.AccountCode == "110505");
        Assert.Equal(credit, cash.Debit);
        Assert.Equal(debit, cash.Credit);
        await SendAsync();
        var replayed = await client.GetFromJsonAsync<AccountingEntryView>(
            $"/api/commerce/v1/accounting/entries/by-document/{documentId:D}");
        Assert.Equal(entry.EntryId, replayed!.EntryId);

        async Task SendAsync()
        {
            using var message = new HttpRequestMessage(HttpMethod.Post,
                $"/api/commerce/v1/work-sessions/{session.WorkSessionId:D}/cash-movements") { Content = JsonContent.Create(request) };
            message.Headers.Add("Idempotency-Key", documentId.ToString("N"));
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
    }
}
