using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Auraly.Application.Expenses;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Contracts.Expenses;
using Auraly.Contracts.Purchasing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed partial class ExpenseCaptureTests(ServerSliceFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task A_cost_concept_uses_the_same_batched_expense_resolution()
    {
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure);
        var cost = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client,
            "6197", "Cost", "General", "Debit");
        using var scope = fixture.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ExpenseService>();
        var store = scope.ServiceProvider.GetRequiredService<IExpenseStore>();
        var user = new ExpenseUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
            new HashSet<string> { ExpensePermissionCodes.Configure, ExpensePermissionCodes.Read, ExpensePermissionCodes.Create });
        var concept = await service.SaveConceptAsync(user, new(Guid.NewGuid(), fixture.BusinessId,
            "Costo de operación", cost.AccountId, null, true));
        Assert.Contains((await service.GetOptionsAsync(user)).ExpenseAccounts, account => account.AccountId == cost.AccountId);
        var date = new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.FromHours(-5));
        var request = new ConfirmExpenseRequest(Guid.NewGuid(), fixture.BusinessId, fixture.SupplierId, null, fixture.BusinessId,
            "COST-" + Guid.NewGuid().ToString("N"), date, date.AddDays(30), "COP", "Costo por concepto", 0, 0, null, null,
            Lines: Enumerable.Range(0, 20).Select(_ => new ExpenseLineInput(null, concept.ConceptId, fixture.BusinessId,
                "Costo", 100, null, "CapitalizedCost", null)).ToArray());
        using var commands = new InventoryBalanceProcessingTests.CommandCounter(new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog);
        var resolved = await store.ResolveAsync(user, request, default);
        Assert.Equal(1, commands.Count);
        Assert.Equal(20, resolved.Lines.Count);
        Assert.All(resolved.Lines, line => Assert.Equal(cost.AccountId, line.ExpenseAccountId));
    }

    [Fact]
    public async Task Direct_accounts_preview_post_replay_and_cancel_without_a_hidden_concept()
    {
        using var client = fixture.CreateAdminClient(ExpensePermissionCodes.Read, ExpensePermissionCodes.Create,
            ExpensePermissionCodes.Cancel, TaxationPermissionCodes.ManageWithholdingRules, TaxationPermissionCodes.ViewWithholdingRules);
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                IF NOT EXISTS(SELECT 1 FROM dbo.TaxProfiles WHERE TenantId=@Tenant AND DianTaxCode=N'01' AND Rate=19 AND IsActive=1)
                  INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,DianTaxCode,Name,Rate,IsActive,CreatedAt)
                  VALUES(NEWID(),@Tenant,N'EXP-IVA19',N'01',N'IVA 19%',19,1,SYSDATETIMEOFFSET());
                """, connection);
            command.Parameters.AddWithValue("@Tenant", fixture.TenantId);
            await command.ExecuteNonQueryAsync();
        }
        var options = (await client.GetFromJsonAsync<ExpenseWorkspaceOptions>("/api/commerce/v1/expenses/options"))!;
        var account = options.ExpenseAccounts.First();
        var tax = options.Taxes!.First(tax => tax.Rate == 19m);
        using var previousResponse = await client.GetAsync($"/api/commerce/v1/taxation/counterparty-profiles/{fixture.SupplierId}");
        var previous = previousResponse.StatusCode == HttpStatusCode.NotFound ? null :
            await previousResponse.Content.ReadFromJsonAsync<CounterpartyTaxProfileView>();
        var classification = "EXP-" + Guid.NewGuid().ToString("N")[..12];
        var rule = new SaveWithholdingRuleRequest(fixture.BusinessId, classification, "Retención gastos de prueba",
            "IncomeTax", "Purchase", "Accrual", "TaxExclusiveAmount", classification, null, 2.5m,
            100_000m, [], new DateOnly(2026, 1, 1), null, true);
        using var ruleResponse = await client.PostAsJsonAsync("/api/commerce/v1/taxation/withholding-rules", rule);
        ruleResponse.EnsureSuccessStatusCode();
        var savedRule = (await ruleResponse.Content.ReadFromJsonAsync<WithholdingRuleView>())!;
        var manualRule = rule with { Code = "MAN-" + Guid.NewGuid().ToString("N")[..12],
            ConceptCode = "MAN-" + Guid.NewGuid().ToString("N")[..12], Name = "Retención agregada manualmente" };
        using var manualRuleResponse = await client.PostAsJsonAsync("/api/commerce/v1/taxation/withholding-rules", manualRule);
        manualRuleResponse.EnsureSuccessStatusCode();
        var savedManualRule = (await manualRuleResponse.Content.ReadFromJsonAsync<WithholdingRuleView>())!;
        SaveWithholdingRuleRequest? oneOffTemplate = null;
        WithholdingRuleView? savedOneOffRule = null;
        try
        {
            using (var profile = await client.PutAsJsonAsync($"/api/commerce/v1/taxation/counterparty-profiles/{fixture.SupplierId}",
                new SaveCounterpartyTaxProfileRequest(fixture.BusinessId, fixture.SupplierId, true, [], "11001")))
                profile.EnsureSuccessStatusCode();
            var date = new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.FromHours(-5));
            var lines = new[] {
                new ExpenseLineInput(account.AccountId, null, fixture.BusinessId,
                    "Servicio distribuido A", 60_000m, tax.TaxProfileId, "DeductibleInputVat", classification),
                new ExpenseLineInput(account.AccountId, null, fixture.BusinessId,
                    "Servicio distribuido B", 60_000m, tax.TaxProfileId, "CapitalizedCost", classification) };
            var request = new ConfirmExpenseRequest(Guid.NewGuid(), fixture.BusinessId, fixture.SupplierId, null,
                fixture.BusinessId, "EXP-" + Guid.NewGuid().ToString("N"), date, date.AddDays(30), "COP", "Gasto directo",
                0, 0, null, null, Lines: lines);
            using var creator = fixture.CreateAdminClient(ExpensePermissionCodes.Create);
            using var previewResponse = await creator.PostAsJsonAsync("/api/commerce/v1/expenses/preview", request);
            Assert.True(previewResponse.IsSuccessStatusCode, await previewResponse.Content.ReadAsStringAsync());
            var preview = (await previewResponse.Content.ReadFromJsonAsync<ExpensePreview>())!;
            Assert.True(preview.CanConfirm);
            Assert.Equal(3_000m, preview.Withholding.WithholdingTotal);
            Assert.Equal(142_800m, preview.Withholding.GrossAmount);
            Assert.Equal(139_800m, preview.Withholding.NetAmount);

            // One batch resolution + rules + profiles, independent of the number of lines.
            using var scope = fixture.Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ExpenseService>();
            var identity = new ExpenseUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
                new HashSet<string> { ExpensePermissionCodes.Create, ExpensePermissionCodes.Read });
            var configuredConcept = new SaveExpenseConceptRequest(Guid.NewGuid(), fixture.BusinessId,
                "Concepto automático de prueba", account.AccountId, classification, true);
            var configurator = identity with { Permissions = new HashSet<string> { ExpensePermissionCodes.Configure } };
            await service.SaveConceptAsync(configurator, configuredConcept);
            var automaticLine = lines[0] with { ExpenseAccountId = null, ConceptId = configuredConcept.ConceptId };
            var automaticRequest = request with { ExpenseId = Guid.NewGuid(),
                SupplierDocumentNumber = Guid.NewGuid().ToString("N"), Lines = [automaticLine] };
            var automaticPreview = await service.PreviewAsync(identity, automaticRequest);
            Assert.Equal(account.AccountId, Assert.Single(automaticPreview.Lines).ExpenseAccountId);
            await Assert.ThrowsAsync<ExpenseValidationException>(() => service.PreviewAsync(identity,
                automaticRequest with { Lines = [automaticLine with { ExpenseAccountId = Guid.NewGuid() }] }));
            await Assert.ThrowsAsync<ExpenseValidationException>(() => service.PreviewAsync(identity,
                automaticRequest with { Lines = [automaticLine with { ConceptId = Guid.NewGuid() }] }));
            await Assert.ThrowsAsync<ExpenseValidationException>(() => service.PreviewAsync(identity,
                automaticRequest with { Lines = [automaticLine with { ConceptId = null }] }));
            var alternateAccount = options.ExpenseAccounts.First(item => item.AccountId != account.AccountId);
            await service.SaveConceptAsync(configurator, configuredConcept with { ExpenseAccountId = alternateAccount.AccountId });
            await Assert.ThrowsAsync<ExpenseConflictException>(() => service.ConfirmAsync(identity,
                automaticRequest.ExpenseId.ToString("N"), automaticRequest with { CalculationHash = automaticPreview.CalculationHash }));
            await service.SaveConceptAsync(configurator, configuredConcept);
            automaticRequest = automaticRequest with { CalculationHash = automaticPreview.CalculationHash };
            await service.ConfirmAsync(identity, automaticRequest.ExpenseId.ToString("N"), automaticRequest);
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var frozen = new SqlCommand("""
                    SELECT account.ConfigurationLockedAt FROM dbo.AccountingAccounts account
                    JOIN dbo.AccountingSourceDocuments source ON source.TenantId=account.TenantId
                    WHERE account.AccountId=@AccountId AND source.SourceDocumentId=@ExpenseId
                      AND source.SourceDocumentType=N'Expense' AND source.AccountingEntryRequired=1;
                    """, connection);
                frozen.Parameters.AddWithValue("@AccountId", account.AccountId);
                frozen.Parameters.AddWithValue("@ExpenseId", automaticRequest.ExpenseId);
                Assert.IsType<DateTimeOffset>(await frozen.ExecuteScalarAsync());
            }
            var automaticDetail = (await service.GetAsync(identity, automaticRequest.ExpenseId))!;
            Assert.Equal(account.AccountId, Assert.Single(automaticDetail.Lines!).ExpenseAccountId);
            Assert.Equal("Processed", automaticDetail.Status);
            Assert.Equal(automaticPreview.Withholding.NetAmount, automaticDetail.Payable!.OriginalAmount);
            await service.SaveConceptAsync(configurator, configuredConcept with { IsActive = false });
            await Assert.ThrowsAsync<ExpenseValidationException>(() => service.PreviewAsync(identity, automaticRequest));
            Assert.True((await service.ConfirmAsync(identity, automaticRequest.ExpenseId.ToString("N"), automaticRequest)).IdempotentReplay);
            await service.SaveConceptAsync(configurator, configuredConcept);
            await service.PreviewAsync(identity, request);
            int? acceptanceCommands = null;
            foreach (var size in new[] { 1, 20, 100 })
            {
                var batch = request with { ExpenseId = Guid.NewGuid(), SupplierDocumentNumber = Guid.NewGuid().ToString("N"),
                    Lines = Enumerable.Range(0, size).Select(_ => automaticLine with { TaxExclusiveAmount = 120_000m / size }).ToArray() };
                using var measuredOperation = new Activity("ExpenseCapture.AcceptanceBudget").Start();
                using var counter = new InventoryBalanceProcessingTests.CommandCounter(new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
                    traceId: measuredOperation.TraceId);
                var watch = Stopwatch.StartNew();
                var calculated = await service.PreviewAsync(identity, batch);
                watch.Stop();
                output.WriteLine($"Preview {size} líneas: {counter.Count} SQL, {watch.ElapsedMilliseconds} ms.");
                Assert.Equal(3, counter.Count);
                Assert.True(watch.ElapsedMilliseconds < (size == 100 ? 1500 : 800));
                Assert.Equal(3_000m, calculated.Withholding.WithholdingTotal);
                var before = counter.Count;
                watch.Restart();
                await service.ConfirmAsync(identity, batch.ExpenseId.ToString("N"), batch with { CalculationHash = calculated.CalculationHash });
                watch.Stop();
                var commands = counter.Count - before;
                output.WriteLine($"Confirmación {size} líneas, incluido motor financiero: {commands} SQL, {watch.ElapsedMilliseconds} ms.");
                acceptanceCommands ??= commands;
                // More lines must never increase the SQL budget of the complete
                // financial operation (including first-use initialization).
                Assert.InRange(commands, 1, acceptanceCommands.Value);
                Assert.True(watch.ElapsedMilliseconds < (size == 100 ? 3000 : 2000));
                Assert.Equal("Processed", (await service.GetAsync(identity, batch.ExpenseId))!.Status);
            }
            using (var noPreview = await SendAsync(client, request)) Assert.Equal(HttpStatusCode.Conflict, noPreview.StatusCode);
            request = request with { CalculationHash = preview.CalculationHash };
            var watchAccept = Stopwatch.StartNew();
            using (var acceptedResponse = await SendAsync(client, request))
            {
                watchAccept.Stop();
                Assert.True(acceptedResponse.StatusCode == HttpStatusCode.Accepted, await acceptedResponse.Content.ReadAsStringAsync());
            }
            output.WriteLine($"Confirmación con contabilización: {watchAccept.ElapsedMilliseconds} ms.");
            Assert.True(watchAccept.ElapsedMilliseconds < 2000);
            var detail = (await client.GetFromJsonAsync<ExpenseDetail>($"/api/commerce/v1/expenses/{request.ExpenseId}"))!;
            Assert.Null(detail.ConceptId);
            Assert.Equal(2, detail.Lines!.Count);
            Assert.Equal(139_800m, detail.Payable!.OriginalAmount);
            Assert.NotNull(detail.Payable.PartySiteId);
            Assert.Equal("Sede principal", detail.Payable.PartySiteName);
            Assert.Equal(3_000m, detail.Withholding!.WithholdingTotal);
            Assert.Equal("Processed", detail.Status);
            var page = (await client.GetFromJsonAsync<ExpensePage>($"/api/commerce/v1/expenses?search={request.SupplierDocumentNumber}&page=1&pageSize=1"))!;
            var listedExpense = Assert.Single(page.Items);
            Assert.Equal(request.ExpenseId, listedExpense.ExpenseId);
            Assert.Equal(detail.Payable.PayableId, listedExpense.PayableId);
            Assert.Equal(detail.Payable.OutstandingAmount, listedExpense.OutstandingAmount);
            Assert.Equal("Posted", listedExpense.AccountingStatus);
            Assert.Null(listedExpense.AccountingErrorMessage);
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var command = new SqlCommand("""
                    SELECT SUM(l.Debit),SUM(l.Credit),SUM(CASE WHEN l.AccountId=@Account THEN l.Debit ELSE 0 END)
                    FROM dbo.AccountingEntryLines l JOIN dbo.AccountingEntries e ON e.EntryId=l.EntryId
                    WHERE e.SourceDocumentId=@Expense AND e.SourceDocumentType=N'Expense';
                    """, connection);
                command.Parameters.AddWithValue("@Account", account.AccountId);
                command.Parameters.AddWithValue("@Expense", request.ExpenseId);
                await using var reader = await command.ExecuteReaderAsync(); await reader.ReadAsync();
                Assert.Equal(142_800m, reader.GetDecimal(0)); Assert.Equal(reader.GetDecimal(0), reader.GetDecimal(1));
                Assert.Equal(131_400m, reader.GetDecimal(2));
            }
            var adjustments = new[] {
                new WithholdingAdjustmentRequest(savedRule.RuleId, "Override", 120_000m, 2_400m, "Tarifa pactada según revisión contable"),
                new WithholdingAdjustmentRequest(savedManualRule.RuleId, "Add", 10_000m, 100m, "Retención específica de esta operación") };
            var adjustedRequest = request with { ExpenseId = Guid.NewGuid(),
                SupplierDocumentNumber = Guid.NewGuid().ToString("N"), CalculationHash = null,
                WithholdingAdjustments = adjustments };
            using (var noPermission = await creator.PostAsJsonAsync("/api/commerce/v1/expenses/preview", adjustedRequest))
                Assert.Equal(HttpStatusCode.Forbidden, noPermission.StatusCode);
            using (var invalidAdjustment = await client.PostAsJsonAsync("/api/commerce/v1/expenses/preview",
                adjustedRequest with { WithholdingAdjustments = [adjustments[0] with { Reason = "" }] }))
                Assert.Equal(HttpStatusCode.BadRequest, invalidAdjustment.StatusCode);
            using var adjustedPreviewResponse = await client.PostAsJsonAsync("/api/commerce/v1/expenses/preview", adjustedRequest);
            adjustedPreviewResponse.EnsureSuccessStatusCode();
            var adjustedPreview = (await adjustedPreviewResponse.Content.ReadFromJsonAsync<ExpensePreview>())!;
            Assert.Equal(2_500m, adjustedPreview.Withholding.WithholdingTotal);
            Assert.Equal(140_300m, adjustedPreview.Withholding.NetAmount);
            Assert.Equal(2, adjustedPreview.Withholding.Adjustments!.Count);
            using (var staleAdjustment = await SendAsync(client, adjustedRequest with {
                CalculationHash = adjustedPreview.CalculationHash,
                WithholdingAdjustments = [adjustments[0] with { Amount = 2_500m }, adjustments[1]] }))
                Assert.Equal(HttpStatusCode.Conflict, staleAdjustment.StatusCode);
            using (var adjustedAcceptance = await SendAsync(client, adjustedRequest with {
                CalculationHash = adjustedPreview.CalculationHash }))
                Assert.Equal(HttpStatusCode.Accepted, adjustedAcceptance.StatusCode);
            var adjustedDetail = (await client.GetFromJsonAsync<ExpenseDetail>(
                $"/api/commerce/v1/expenses/{adjustedRequest.ExpenseId}"))!;
            Assert.Equal(140_300m, adjustedDetail.Payable!.OriginalAmount);
            Assert.Equal(2_500m, adjustedDetail.Withholding!.WithholdingTotal);
            Assert.Equal("Override", adjustedDetail.Withholding.Adjustments![0].Action);
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var command = new SqlCommand("""
                    SELECT AdjustmentsJson FROM dbo.DocumentWithholdingSnapshots
                    WHERE DocumentId=@Id AND DocumentType=N'Expense';
                    """, connection);
                command.Parameters.AddWithValue("@Id", adjustedRequest.ExpenseId);
                Assert.Contains("Tarifa pactada", (string)(await command.ExecuteScalarAsync())!);
            }
            Guid manualAccountId;
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var accountQuery = new SqlCommand("""
                    SELECT TOP(1) AccountId FROM dbo.AccountingAccounts
                    WHERE TenantId=@TenantId AND AccountType=N'Liability' AND IsActive=1 AND AllowsPosting=1
                    ORDER BY CASE WHEN Code LIKE N'236%' THEN 0 ELSE 1 END,Code;
                    """, connection);
                accountQuery.Parameters.AddWithValue("@TenantId", fixture.TenantId);
                manualAccountId = (Guid)(await accountQuery.ExecuteScalarAsync())!;
            }
            var manualTemplate = rule with { Code = "ONE-" + Guid.NewGuid().ToString("N")[..12],
                Name = "ReteICA puntual", Kind = WithholdingKinds.IndustryCommerce,
                ConceptCode = null, JurisdictionCode = "11001", Rate = 1m, MinimumBase = 0,
                AppliesAutomatically = false, DefaultAccountId = manualAccountId };
            oneOffTemplate = manualTemplate;
            using (var savedTemplate = await client.PostAsJsonAsync(
                "/api/commerce/v1/taxation/withholding-rules", manualTemplate))
            {
                Assert.True(savedTemplate.IsSuccessStatusCode, await savedTemplate.Content.ReadAsStringAsync());
                savedOneOffRule = (await savedTemplate.Content.ReadFromJsonAsync<WithholdingRuleView>())!;
            }
            var manualId = Guid.NewGuid();
            var manualAdjustment = new WithholdingAdjustmentRequest(Guid.Empty, "Manual", 120_000m,
                1_200m, "Aplicación puntual revisada", manualId, WithholdingKinds.IndustryCommerce,
                "ReteICA puntual", 1m, "11001", manualAccountId);
            var oneOffRequest = request with { ExpenseId = Guid.NewGuid(),
                SupplierDocumentNumber = Guid.NewGuid().ToString("N"), CalculationHash = null,
                WithholdingAdjustments = [manualAdjustment] };
            using (var invalidAccount = await client.PostAsJsonAsync(
                "/api/commerce/v1/expenses/preview", oneOffRequest with {
                    WithholdingAdjustments = [manualAdjustment with { AccountId = account.AccountId }] }))
                Assert.Equal(HttpStatusCode.BadRequest, invalidAccount.StatusCode);
            using (var duplicateType = await client.PostAsJsonAsync(
                "/api/commerce/v1/expenses/preview", oneOffRequest with {
                    WithholdingAdjustments = [manualAdjustment with { Kind = WithholdingKinds.IncomeTax,
                        JurisdictionCode = null }] }))
                Assert.Equal(HttpStatusCode.BadRequest, duplicateType.StatusCode);
            using var oneOffPreviewResponse = await client.PostAsJsonAsync(
                "/api/commerce/v1/expenses/preview", oneOffRequest);
            Assert.True(oneOffPreviewResponse.IsSuccessStatusCode,
                await oneOffPreviewResponse.Content.ReadAsStringAsync());
            var oneOffPreview = (await oneOffPreviewResponse.Content.ReadFromJsonAsync<ExpensePreview>())!;
            Assert.Equal(4_200m, oneOffPreview.Withholding.WithholdingTotal);
            Assert.Contains(oneOffPreview.Withholding.Lines,
                line => line.ManualLineId == manualId && line.AccountId == manualAccountId);
            using (var acceptedOneOff = await SendAsync(client,
                oneOffRequest with { CalculationHash = oneOffPreview.CalculationHash }))
                Assert.Equal(HttpStatusCode.Accepted, acceptedOneOff.StatusCode);
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var evidence = new SqlCommand("""
                    SELECT l.RuleId,l.AccountId,j.Credit
                    FROM dbo.DocumentWithholdingLines l
                    JOIN dbo.AccountingEntries e ON e.SourceDocumentId=l.DocumentId
                      AND e.SourceDocumentType=N'Expense'
                    JOIN dbo.AccountingEntryLines j ON j.EntryId=e.EntryId
                      AND j.AccountId=l.AccountId AND j.Credit=l.Amount
                    WHERE l.DocumentId=@ExpenseId AND l.ManualLineId=@ManualId;
                    """, connection);
                evidence.Parameters.AddWithValue("@ExpenseId", oneOffRequest.ExpenseId);
                evidence.Parameters.AddWithValue("@ManualId", manualId);
                await using var reader = await evidence.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.IsDBNull(0));
                Assert.Equal(manualAccountId, reader.GetGuid(1));
                Assert.Equal(1_200m, reader.GetDecimal(2));
            }
            using var excludedPreviewResponse = await client.PostAsJsonAsync("/api/commerce/v1/expenses/preview",
                request with { ExpenseId = Guid.NewGuid(), CalculationHash = null,
                    WithholdingAdjustments = [new WithholdingAdjustmentRequest(savedRule.RuleId,
                        "Exclude", null, null, "No aplica en esta operación")] });
            excludedPreviewResponse.EnsureSuccessStatusCode();
            var excludedPreview = (await excludedPreviewResponse.Content.ReadFromJsonAsync<ExpensePreview>())!;
            Assert.Empty(excludedPreview.Withholding.Lines);
            Assert.Equal(0m, excludedPreview.Withholding.WithholdingTotal);
            // Current tax configuration cannot change an accepted replay.
            using (var changed = await client.PutAsJsonAsync($"/api/commerce/v1/taxation/withholding-rules/{savedRule.RuleId}", rule with { Rate = 3m }))
                changed.EnsureSuccessStatusCode();
            using (var replay = await SendAsync(client, request))
            {
                replay.EnsureSuccessStatusCode(); Assert.True((await replay.Content.ReadFromJsonAsync<ExpenseAcceptance>())!.IdempotentReplay);
            }
            using (var stale = await SendAsync(client, request with { ExpenseId = Guid.NewGuid(), SupplierDocumentNumber = Guid.NewGuid().ToString("N") }))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using (var cancel = await client.PostAsJsonAsync($"/api/commerce/v1/expenses/{request.ExpenseId}/cancel",
                new CancelExpenseRequest(Guid.NewGuid(), "Servicio no realizado")))
                Assert.True(cancel.IsSuccessStatusCode, await cancel.Content.ReadAsStringAsync());
            var cancelled = (await client.GetFromJsonAsync<ExpenseDetail>($"/api/commerce/v1/expenses/{request.ExpenseId}"))!;
            Assert.Equal("Cancelled", cancelled.Status);
            Assert.Equal(0m, cancelled.Payable!.OutstandingAmount);
            using (var internalVat = await client.PostAsJsonAsync("/api/commerce/v1/expenses/preview", request with { PurchaseEvidenceType = "InternalReceiptVoucher" }))
                Assert.Equal(HttpStatusCode.BadRequest, internalVat.StatusCode);
            using (var legacyInternalVat = await SendAsync(client, request with { ExpenseId=Guid.NewGuid(), Lines=null,
                ConceptId=Guid.NewGuid(), TaxExclusiveAmount=100_000m,VatAmount=19_000m,
                PurchaseEvidenceType="InternalReceiptVoucher",CalculationHash=null }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, legacyInternalVat.StatusCode);
                var problem = await legacyInternalVat.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                Assert.Contains("Registra este comprobante interno por líneas", problem.GetProperty("detail").GetString());
            }
            using (var foreignAccount = await client.PostAsJsonAsync("/api/commerce/v1/expenses/preview", request with { Lines = [lines[0] with { ExpenseAccountId = Guid.NewGuid() }] }))
                Assert.Equal(HttpStatusCode.BadRequest, foreignAccount.StatusCode);
            using (var forbidden = fixture.CreateAdminClient(ExpensePermissionCodes.Read))
            using (var response = await forbidden.PostAsJsonAsync("/api/commerce/v1/expenses/preview", request))
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            if (savedOneOffRule is not null && oneOffTemplate is not null)
            {
                using var deactivateOneOff = await client.PutAsJsonAsync(
                    $"/api/commerce/v1/taxation/withholding-rules/{savedOneOffRule.RuleId}",
                    oneOffTemplate with { IsActive = false });
                deactivateOneOff.EnsureSuccessStatusCode();
            }
            using var deactivateManual = await client.PutAsJsonAsync(
                $"/api/commerce/v1/taxation/withholding-rules/{savedManualRule.RuleId}", manualRule with { IsActive = false });
            deactivateManual.EnsureSuccessStatusCode();
            using var deactivate = await client.PutAsJsonAsync($"/api/commerce/v1/taxation/withholding-rules/{savedRule.RuleId}", rule with { IsActive = false });
            deactivate.EnsureSuccessStatusCode();
            using var restore = await client.PutAsJsonAsync($"/api/commerce/v1/taxation/counterparty-profiles/{fixture.SupplierId}",
                new SaveCounterpartyTaxProfileRequest(fixture.BusinessId, fixture.SupplierId,
                    previous?.AppliesWithholding ?? false, previous?.Responsibilities ?? [], previous?.JurisdictionCode));
            restore.EnsureSuccessStatusCode();
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, ConfirmExpenseRequest request)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/expenses/confirm") { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", request.ExpenseId.ToString("N"));
        return await client.SendAsync(message);
    }
}
