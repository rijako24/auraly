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


    [Theory]
    [InlineData("In", "429595", 0, 1250.75)]
    [InlineData("Out", "51959502", 1250.75, 0)]
    public async Task Cash_movement_posts_the_selected_counterpart_once(string direction, string code, decimal debit, decimal credit)
    {
        var userId = await fixture.CreateWorkSessionUserAsync("puc-motivo-caja");
        using var client = fixture.CreateUserClient(userId, WorkSessionPermissionCodes.Read,
            Auraly.Contracts.Catalog.CatalogPermissionCodes.Update, WorkSessionPermissionCodes.ManageCash, AccountingPermissionCodes.Read);
        var options = await client.GetFromJsonAsync<AccountingAccountOptionPage>(
            $"/api/commerce/v1/accounting/account-options?search={code}");
        var account = Assert.Single(options!.Items, item => item.Code == code);
        var reasonId = Guid.NewGuid();
        var sideId = Guid.Parse(direction=="In" ? "75300003-0000-0000-0000-000000000002" : "75300003-0000-0000-0000-000000000001");
        var concept = new Auraly.Contracts.Catalog.SaveFinancialConceptRequest(reasonId, reasonId.ToString("N"),
            $"Movimiento contable {direction}", account.AccountId, sideId, false,false,false,true,10,UseForCashMovements:true);
        var path = $"/api/commerce/v1/financial-concepts/{reasonId:D}?page=1&pageSize=20";
        using var reason = await client.PutAsJsonAsync(path, concept);
        Assert.True(reason.IsSuccessStatusCode, await reason.Content.ReadAsStringAsync());
        var saved = (await reason.Content.ReadFromJsonAsync<Auraly.Contracts.Catalog.FinancialConceptSaveResult>())!.Concept;
        Assert.True(saved.UseForCashMovements);
        foreach (var filter in new[] { "In", "Out" })
        {
            var items = await client.GetFromJsonAsync<CashMovementReasonView[]>(
                $"{CashReasonsPath}?businessId={fixture.BusinessId:D}&direction={filter}");
            Assert.All(items!, item => Assert.Equal(filter, item.Direction));
            Assert.Equal(filter == direction, items!.Any(item => item.ReasonId == reasonId));
        }
        using var stale = await client.PutAsJsonAsync(path, concept with { RowVersion = new byte[8] });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var open = await client.PostAsJsonAsync("/api/commerce/v1/work-sessions/current",
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, OpeningCash: 5_000m, CostCenterId: fixture.BusinessId));
        Assert.True(open.IsSuccessStatusCode, await open.Content.ReadAsStringAsync());
        var session = (await open.Content.ReadFromJsonAsync<WorkSessionView>())!;
        // Changing the workstation center does not replace the session opening center.
        var movementCenter = Guid.NewGuid();
        using var admin = fixture.CreateAdminClient(AccountingPermissionCodes.Configure, AccountingPermissionCodes.Read);
        using var created = await admin.PostAsJsonAsync("/api/commerce/v1/accounting/cost-centers",
            new CreateCostCenterRequest(movementCenter, fixture.TenantId, $"MC-{movementCenter:N}"[..16], "Centro de movimiento"));
        created.EnsureSuccessStatusCode();
        var documentId = Guid.NewGuid();
        var request = new ConfirmCashMovementRequest(documentId, fixture.BusinessId, session.WorkSessionId,
            reasonId, 1250.75m, DateTimeOffset.UtcNow, null, null, movementCenter, direction, account.AccountId);

        await SendAsync();
        var entry = (await client.GetFromJsonAsync<AccountingEntryView>(
            $"/api/commerce/v1/accounting/entries/by-document/{documentId:D}"))!;
        Assert.Equal(2, entry.Lines.Count);
        Assert.All(entry.Lines, line => Assert.Equal(movementCenter, line.CostCenterId));
        var counterpart = Assert.Single(entry.Lines, line => line.AccountCode == code);
        Assert.Equal(debit, counterpart.Debit);
        Assert.Equal(credit, counterpart.Credit);
        var cash = Assert.Single(entry.Lines, line => line.AccountCode == "110505");
        Assert.Equal(credit, cash.Debit);
        Assert.Equal(debit, cash.Credit);
        using var disabled = await client.PutAsJsonAsync(path, concept with { RowVersion=saved.RowVersion, IsActive=false });
        Assert.True(disabled.IsSuccessStatusCode, await disabled.Content.ReadAsStringAsync());
        var remaining = await client.GetFromJsonAsync<CashMovementReasonView[]>(
            $"{CashReasonsPath}?businessId={fixture.BusinessId:D}&direction={direction}");
        Assert.DoesNotContain(remaining!, item => item.ReasonId == reasonId);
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
