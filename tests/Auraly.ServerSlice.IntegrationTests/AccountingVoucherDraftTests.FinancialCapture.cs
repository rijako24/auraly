using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Auraly.Commerce.Accounting.Application;
using Microsoft.Extensions.DependencyInjection;
using Auraly.Commerce.Accounting.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class AccountingVoucherDraftTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task New_and_preexisting_drafts_bind_source_references_once_on_concurrent_send(bool preexistingDraft, bool generalJournal)
    {
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.Activate, AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend);
        using (var defaults = await client.PutAsync("/api/commerce/v1/accounting/defaults", null)) defaults.EnsureSuccessStatusCode();
        using (var activate = await client.PostAsJsonAsync("/api/commerce/v1/accounting/activate",
            new ActivateAccountingRequest(new(2026, 1, 1), "COP", "ZeroDeclared"))) activate.EnsureSuccessStatusCode();
        var cash = generalJournal
            ? await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "4194", "Revenue", "General", "Credit")
            : await PortfolioOriginalAccountScenario.CreateCashAuxiliaryAsync(fixture, client);
        var expense = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client,
            "5194", "Expense", "General", "Debit");
        var documentId = Guid.NewGuid(); var priorReference = Guid.NewGuid();
        var command = new SaveVoucherDraftRequest(documentId, AccountingManualDocumentTypes.ManualVoucher,
            new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero), "MANUAL_VOUCHER", "Egreso sin identidad adicional", null,
            [new(expense.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Gasto", 100, 0, LineId: Guid.NewGuid(),
                FinancialGroupId: preexistingDraft ? priorReference : documentId),
             new(cash.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Contrapartida", 0, generalJournal ? 60 : 100, LineId: Guid.NewGuid(),
                FinancialGroupId: preexistingDraft ? priorReference : documentId),
             .. (generalJournal ? new VoucherDraftLine[] { new(cash.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Otra contrapartida", 0, 40,
                 LineId: Guid.NewGuid(), FinancialGroupId: documentId) } : [])],
            null, null, MainPartyId: fixture.SupplierPartyId, PayloadVersion: 4, VoucherTypeCode: generalJournal ? "Accounting" : "Disbursement");
        using var scope = fixture.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAccountingStore>();
        var identity = new AccountingUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
            new HashSet<string> { AccountingPermissionCodes.Read, AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend });
        VoucherDraftView saved;
        if (preexistingDraft)
            saved = await store.SaveVoucherDraftAsync(identity, command, default);
        else
        {
            using var save = await client.PutAsJsonAsync($"/api/commerce/v1/accounting/manual/drafts/{documentId}", command);
            Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
            saved = (await save.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        }
        var path = $"/api/commerce/v1/accounting/manual/drafts/{documentId}";
        var sends = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion))));
        var posted = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
        Assert.Equal("Posted", posted.Status);
        Assert.NotNull(posted.Row.EntryId);
        foreach (var response in sends)
        {
            using (response)
            {
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                var observed = (await response.Content.ReadFromJsonAsync<VoucherDraftView>())!;
                if (observed.Status == "Posted") Assert.Equal(posted.Row.EntryId, observed.Row.EntryId);
                else Assert.Null(observed.Row.EntryId);
            }
        }
        Assert.All(posted.Lines, line => Assert.Equal(documentId, line.Value.FinancialGroupId));
        if (generalJournal)
        {
            Assert.Empty(posted.FinancialEffects!.DirectMovements); Assert.Empty(posted.FinancialEffects.Positions);
            Assert.Empty(posted.FinancialEffects.Payments); Assert.Equal(3, posted.Lines.Count);
        }
        else Assert.Equal(documentId, Assert.Single(posted.FinancialEffects!.DirectMovements).GroupId);
        await using var connection = new SqlConnection(fixture.ConnectionString); await connection.OpenAsync();
        async Task<string> SourceHash()
        {
            await using var read = new SqlCommand("SELECT CONVERT(varchar(64),PayloadHash,2) FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id AND BusinessId=@Business", connection);
            read.Parameters.AddWithValue("@Id", documentId); read.Parameters.AddWithValue("@Business", fixture.BusinessId);
            return (string)(await read.ExecuteScalarAsync())!;
        }
        // Recreate an already accepted pre-cutover wire shape in the isolated
        // fixture. Its arbitrary historical reference and hash must remain frozen.
        if (preexistingDraft)
        {
            string json;
            await using (var read = new SqlCommand("SELECT PayloadJson FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id", connection))
            {
                read.Parameters.AddWithValue("@Id", documentId); json = (string)(await read.ExecuteScalarAsync())!;
            }
            var historical = JsonNode.Parse(json)!;
            foreach (var line in historical["Lines"]!.AsArray()) line!["FinancialGroupId"] = priorReference;
            foreach (var movement in historical["FinancialEffects"]!["DirectMovements"]!.AsArray()) movement!["GroupId"] = priorReference;
            json = historical.ToJsonString();
            await using var seedHistory = new SqlCommand("""
                SET XACT_ABORT ON; BEGIN TRANSACTION;
                UPDATE dbo.AccountingSourceDocuments SET PayloadJson=@Json,PayloadHash=@Hash WHERE SourceDocumentId=@Id AND BusinessId=@Business;
                UPDATE dbo.AccountingPostingJobs SET SourcePayloadHash=@Hash WHERE SourceDocumentId=@Id AND BusinessId=@Business;
                COMMIT TRANSACTION;
                """, connection);
            seedHistory.Parameters.AddWithValue("@Id", documentId); seedHistory.Parameters.AddWithValue("@Business", fixture.BusinessId);
            seedHistory.Parameters.AddWithValue("@Json", json); seedHistory.Parameters.AddWithValue("@Hash", SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            await seedHistory.ExecuteNonQueryAsync();
            var history = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
            Assert.All(history.Lines, line => Assert.Equal(priorReference, line.Value.FinancialGroupId));
            Assert.Equal(priorReference, Assert.Single(history.FinancialEffects!.DirectMovements).GroupId);
        }
        var originalHash = await SourceHash();
        using (var repeated = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion)))
            Assert.True(repeated.IsSuccessStatusCode, await repeated.Content.ReadAsStringAsync());
        Assert.Equal(originalHash, await SourceHash());
        await using var counts = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id),
              COUNT(*),SUM(DebitTotal),SUM(CreditTotal) FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id;
            """, connection);
        counts.Parameters.AddWithValue("@Id", documentId);
        await using var reader = await counts.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0)); Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(100m, reader.GetDecimal(2)); Assert.Equal(100m, reader.GetDecimal(3));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public async Task Unsent_legacy_manual_draft_can_be_upgraded_to_identified_financial_capture(int? legacyVersion)
    {
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.ManualCreate);
        var accounts = (await client.GetFromJsonAsync<AccountingAccountView[]>("/api/commerce/v1/accounting/accounts"))!;
        var expense = accounts.Single(account => account.Code == "519595");
        var cash = accounts.Single(account => account.Code == "110505");
        var id = Guid.NewGuid();
        var path = $"/api/commerce/v1/accounting/manual/drafts/{id:D}";
        var legacy = new SaveVoucherDraftRequest(id, AccountingManualDocumentTypes.ManualVoucher,
            new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero), "MANUAL_VOUCHER", "Captura anterior", null,
            [new(expense.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Gasto", 100, 0,
                LineId: legacyVersion == 2 ? Guid.NewGuid() : null),
             new(cash.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Caja", 0, 100,
                LineId: legacyVersion == 2 ? Guid.NewGuid() : null)],
            null, null, MainPartyId: fixture.SupplierPartyId, PayloadVersion: legacyVersion);
        using var firstSave = await client.PutAsJsonAsync(path, legacy);
        Assert.True(firstSave.IsSuccessStatusCode, await firstSave.Content.ReadAsStringAsync());
        var first = (await firstSave.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        var upgraded = legacy with
        {
            Description = "Captura financiera",
            RowVersion = first.RowVersion,
            PayloadVersion = 4,
            VoucherTypeCode = "Accounting",
            Lines = first.Lines.Select(line => line.Value with { LineId = line.Value.LineId ?? Guid.NewGuid() }).ToArray()
        };
        using var upgradeSave = await client.PutAsJsonAsync(path, upgraded);
        Assert.True(upgradeSave.IsSuccessStatusCode, await upgradeSave.Content.ReadAsStringAsync());
        var saved = (await upgradeSave.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        Assert.Equal(4, saved.PayloadVersion);
        Assert.All(saved.Lines, line => Assert.NotNull(line.Value.LineId));
        using var downgrade = await client.PutAsJsonAsync(path, legacy with { RowVersion = saved.RowVersion });
        Assert.Equal(HttpStatusCode.Conflict, downgrade.StatusCode);
    }

    [Fact]
    public async Task Financial_voucher_requires_a_main_party_to_post_but_can_be_saved_incomplete()
    {
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.Activate, AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend);
        using (var defaults = await client.PutAsJsonAsync("/api/commerce/v1/accounting/defaults", new { }))
            Assert.True(defaults.IsSuccessStatusCode, await defaults.Content.ReadAsStringAsync());
        using (var activation = await client.PostAsJsonAsync("/api/commerce/v1/accounting/activate",
            new ActivateAccountingRequest(new(2026, 1, 1), "COP", "ZeroDeclared")))
            Assert.True(activation.IsSuccessStatusCode, await activation.Content.ReadAsStringAsync());
        var accounts = (await client.GetFromJsonAsync<AccountingAccountView[]>("/api/commerce/v1/accounting/accounts"))!;
        var expense = accounts.Single(account => account.Code == "519595");
        var cash = accounts.Single(account => account.Code == "110505");
        var id = Guid.NewGuid();
        var request = new SaveVoucherDraftRequest(id, AccountingManualDocumentTypes.ManualVoucher,
            new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero), "MANUAL_VOUCHER", "Comprobante incompleto", null,
            [new(expense.AccountId, null, fixture.BusinessId, "Gasto", 100, 0, LineId: Guid.NewGuid()),
             new(cash.AccountId, null, fixture.BusinessId, "Caja", 0, 100, LineId: Guid.NewGuid())],
            null, null, PayloadVersion: 4, VoucherTypeCode: "Accounting");
        var path = $"/api/commerce/v1/accounting/manual/drafts/{id:D}";
        using var save = await client.PutAsJsonAsync(path, request);
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var saved = (await save.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        using var send = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion));
        Assert.Equal(HttpStatusCode.BadRequest, send.StatusCode);
        Assert.Contains("tercero principal", await send.Content.ReadAsStringAsync());
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var effects = new SqlCommand("SELECT COUNT(*) FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id", connection);
        effects.Parameters.AddWithValue("@Id", id);
        Assert.Equal(0, (int)(await effects.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public async Task Legacy_capture_cannot_bypass_the_financial_engine_for_a_classified_cash_account(int? payloadVersion)
    {
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.Activate, AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend);
        using (var defaults = await client.PutAsJsonAsync("/api/commerce/v1/accounting/defaults", new { }))
            Assert.True(defaults.IsSuccessStatusCode, await defaults.Content.ReadAsStringAsync());
        using (var activation = await client.PostAsJsonAsync("/api/commerce/v1/accounting/activate",
            new ActivateAccountingRequest(new(2026, 1, 1), "COP", "ZeroDeclared")))
            Assert.True(activation.IsSuccessStatusCode, await activation.Content.ReadAsStringAsync());
        var cash = await PortfolioOriginalAccountScenario.CreateCashAuxiliaryAsync(fixture, client);
        var accounts = (await client.GetFromJsonAsync<AccountingAccountView[]>("/api/commerce/v1/accounting/accounts"))!;
        var expense = accounts.Single(account => account.Code == "519595");
        var id = Guid.NewGuid();
        var request = new SaveVoucherDraftRequest(id, AccountingManualDocumentTypes.ManualVoucher,
            new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero), "MANUAL_VOUCHER", "Caja sin efecto vinculado", null,
            [new(expense.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Gasto", 100, 0,
                LineId: payloadVersion == 2 ? Guid.NewGuid() : null),
             new(cash.AccountId, null, fixture.BusinessId, "Salida de caja", 0, 100,
                LineId: payloadVersion == 2 ? Guid.NewGuid() : null)], null, null, PayloadVersion: payloadVersion);
        var path = $"/api/commerce/v1/accounting/manual/drafts/{id}";
        using var saving = await client.PutAsJsonAsync(path, request);
        Assert.True(saving.IsSuccessStatusCode, await saving.Content.ReadAsStringAsync());
        var saved = (await saving.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        using var sending = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion));
        Assert.Equal(HttpStatusCode.BadRequest, sending.StatusCode);
        var rejection = await sending.Content.ReadAsStringAsync();
        Assert.Contains("captura financiera", rejection);
        Assert.Contains("no se contabilizó ni se registró un pago", rejection);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var effects = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id)
              +(SELECT COUNT(*) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id)
              +(SELECT COUNT(*) FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id)
              +(SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE DocumentId=@Id);
            """, connection);
        effects.Parameters.AddWithValue("@Id", id);
        Assert.Equal(0, (int)(await effects.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Financial_capture_reopens_its_links_and_evidence_without_reserving_and_clone_clears_consumable_references()
    {
        using var client=fixture.CreateAdminClient(AccountingPermissionCodes.Read,AccountingPermissionCodes.ManualCreate);
        var accounts=(await client.GetFromJsonAsync<AccountingAccountView[]>("/api/commerce/v1/accounting/accounts"))!;
        var control=accounts.Single(account=>account.Code=="220505");
        var bank=accounts.Single(account=>account.Code=="111005");
        var id=Guid.NewGuid();var copyId=Guid.NewGuid();var positionId=Guid.NewGuid();var originId=Guid.NewGuid();
        await using var connection=new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        Assert.StartsWith("AuralyServerSlice_",connection.Database);
        Guid siteId;
        await using(var site=new SqlCommand("SELECT PartySiteId FROM dbo.PartySites WHERE PartyId=@PartyId AND IsPrimary=1 AND IsActive=1;",connection))
        {
            site.Parameters.AddWithValue("@PartyId",fixture.SupplierPartyId);
            siteId=(Guid)(await site.ExecuteScalarAsync()??throw new InvalidOperationException("The supplier has no primary site."));
        }
        try
        {
            // A real shape of a commercial-only historical obligation. Saving
            // its reference must not reconcile, settle or invent its opening GL.
            await using(var seed=new SqlCommand("""
                SET XACT_ABORT ON; BEGIN TRANSACTION;
                DECLARE @Hash binary(32)=HASHBYTES('SHA2_256',CONVERT(varbinary(max),'{}'));
                INSERT dbo.AccountingSourceDocuments(SourceDocumentId,SourceDocumentType,TenantId,BusinessId,PayloadJson,
                  PayloadHash,OccurredAt,AcceptedAt,AccountingEntryRequired)
                VALUES(@Origin,N'FinancialCaptureTest',@TenantId,@BusinessId,N'{}',@Hash,'2025-12-31T12:00:00+00:00',SYSUTCDATETIME(),0);
                INSERT dbo.AccountingPostingJobs(AccountingPostingJobId,TenantId,BusinessId,SourceDocumentId,SourceDocumentType,
                  SourcePayloadHash,OccurredAt,AccountingEntryRequired,Status,AttemptCount,CreatedAt,CompletedAt)
                VALUES(NEWID(),@TenantId,@BusinessId,@Origin,N'FinancialCaptureTest',@Hash,'2025-12-31T12:00:00+00:00',0,
                  N'CommercialEffectsApplied',1,SYSUTCDATETIME(),SYSUTCDATETIME());
                INSERT dbo.Payables(PayableId,BusinessId,SupplierId,PartySiteId,SourceDocumentId,SourceDocumentType,
                  DocumentNumber,CurrencyCode,OriginalAmount,OutstandingAmount,DueDate,Status,CreatedAt)
                VALUES(@Position,@BusinessId,@SupplierId,@Site,@Origin,N'FinancialCaptureTest',N'CAP-2025',N'COP',100,100,
                  '2026-09-30T12:00:00+00:00',N'Open',SYSUTCDATETIME());
                INSERT dbo.PayableTransactions(PayableTransactionId,PayableId,TransactionType,Amount,SourceDocumentId,OccurredAt,CreatedAt)
                VALUES(NEWID(),@Position,N'Opening',100,@Origin,'2025-12-31T12:00:00+00:00',SYSUTCDATETIME());
                COMMIT TRANSACTION;
                """,connection))
            {
                seed.Parameters.AddWithValue("@Origin",originId);seed.Parameters.AddWithValue("@Position",positionId);
                seed.Parameters.AddWithValue("@TenantId",fixture.TenantId);seed.Parameters.AddWithValue("@BusinessId",fixture.BusinessId);
                seed.Parameters.AddWithValue("@SupplierId",fixture.SupplierId);seed.Parameters.AddWithValue("@Site",siteId);
                await seed.ExecuteNonQueryAsync();
            }
            using (var unscoped = await client.GetAsync("/api/commerce/v1/accounting/open-positions?subledgerKind=All&page=1&pageSize=10"))
                Assert.Equal(HttpStatusCode.BadRequest, unscoped.StatusCode);
            var allKinds = await client.GetFromJsonAsync<AccountingOpenPositionPage>(
                $"/api/commerce/v1/accounting/open-positions?subledgerKind=All&partyId={fixture.SupplierPartyId:D}&search=CAP-2025&page=1&pageSize=10");
            Assert.NotNull(allKinds);
            Assert.Contains(allKinds.Items, position => position.SubledgerKind == "Payable" &&
                position.SubledgerId == positionId && position.OpeningLinkIssue is not null);
            var partyNameSearch = await client.GetFromJsonAsync<AccountingOpenPositionPage>(
                $"/api/commerce/v1/accounting/open-positions?subledgerKind=All&partyId={fixture.SupplierPartyId:D}&search=Proveedor%20E2E&page=1&pageSize=50");
            Assert.Contains(partyNameSearch!.Items, position => position.SubledgerId == positionId);
            var groupId=Guid.NewGuid();
            var evidence=new VoucherPaymentEvidence("VISA","APROBACION-1",100m,"Evidencia de la captura");
            var input=new SaveVoucherDraftRequest(id,AccountingManualDocumentTypes.ManualVoucher,
                new(2026,10,23,12,0,0,TimeSpan.Zero),"MANUAL_VOUCHER","Captura financiera","REF-CAPTURA",[
                    new(control.AccountId,fixture.SupplierPartyId,fixture.BusinessId,"Abono por preparar",100,0,"CAP-2025",Guid.NewGuid(),
                        ExistingPosition:new("Payable",positionId),FinancialGroupId:groupId,DueDate:new(2026,9,30,12,0,0,TimeSpan.Zero),PartySiteId:siteId),
                    new(bank.AccountId,fixture.SupplierPartyId,fixture.BusinessId,"Tesorería por preparar",0,100,"REF-MEDIO",Guid.NewGuid(),
                        FinancialGroupId:groupId,PaymentEvidence:evidence)],null,null,
                MainPartyId:fixture.SupplierPartyId,PayloadVersion:4,VoucherTypeCode:"Disbursement");
            var path=$"/api/commerce/v1/accounting/manual/drafts/{id:D}";
            using(var rejectedLegacy=await client.PutAsJsonAsync(path,input with{PayloadVersion=2,VoucherTypeCode=null}))
                Assert.Equal(HttpStatusCode.BadRequest,rejectedLegacy.StatusCode);
            using var savedResponse=await client.PutAsJsonAsync(path,input);
            Assert.True(savedResponse.IsSuccessStatusCode,await savedResponse.Content.ReadAsStringAsync());
            var saved=(await savedResponse.Content.ReadFromJsonAsync<VoucherDraftView>())!;
            var reopened=(await client.GetFromJsonAsync<VoucherDraftView>(path))!;
            Assert.Equal("Disbursement",reopened.VoucherTypeCode);
            Assert.Equal(4,reopened.PayloadVersion);
            Assert.Null(reopened.SentAt);
            Assert.Null(reopened.FinancialEffects);
            Assert.Equal(input.Lines.Select(line=>line with { FinancialGroupId=id }),reopened.Lines.Select(line=>line.Value));
            Assert.All(reopened.Lines,line=>Assert.Equal(id,line.Value.FinancialGroupId));
            using(var replayResponse=await client.PutAsJsonAsync(path,input))
            {
                Assert.True(replayResponse.IsSuccessStatusCode,await replayResponse.Content.ReadAsStringAsync());
                Assert.Equal(saved.RowVersion,(await replayResponse.Content.ReadFromJsonAsync<VoucherDraftView>())!.RowVersion);
            }
            using(var wrongTarget=await client.PutAsJsonAsync(path,input with{RowVersion=saved.RowVersion,
                Lines=[input.Lines[0] with{ExistingPosition=new("Payable",Guid.NewGuid())},input.Lines[1]]}))
                Assert.Equal(HttpStatusCode.BadRequest,wrongTarget.StatusCode);
            using(var copied=await client.PostAsJsonAsync($"/api/commerce/v1/accounting/documents/{id:D}/clone",
                new CloneVoucherDraftRequest(copyId,new(2026,11,1,12,0,0,TimeSpan.Zero))))
            {
                Assert.True(copied.IsSuccessStatusCode,await copied.Content.ReadAsStringAsync());
                var copy=(await copied.Content.ReadFromJsonAsync<VoucherDraftView>())!;
                Assert.Equal(4,copy.PayloadVersion);Assert.Equal("Disbursement",copy.VoucherTypeCode);
                Assert.Empty(copy.Lines.Select(line=>line.Value.LineId).Intersect(saved.Lines.Select(line=>line.Value.LineId)));
                Assert.All(copy.Lines,line=>{Assert.Null(line.Value.ExistingPosition);Assert.Null(line.Value.FinancialGroupId);
                    Assert.Null(line.Value.PaymentEvidence);Assert.Null(line.Value.DueDate);Assert.Null(line.Value.Reference);});
            }
            await using var unchanged=new SqlCommand("""
                SELECT (SELECT COUNT(*) FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId IN(@Id,@Copy)),
                  (SELECT COUNT(*) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId IN(@Id,@Copy)),
                  (SELECT COUNT(*) FROM dbo.SupplierPaymentApplications WHERE PayableId=@Position),
                  OutstandingAmount FROM dbo.Payables WHERE PayableId=@Position;
                """,connection);
            unchanged.Parameters.AddWithValue("@Id",id);unchanged.Parameters.AddWithValue("@Copy",copyId);unchanged.Parameters.AddWithValue("@Position",positionId);
            await using var reader=await unchanged.ExecuteReaderAsync();await reader.ReadAsync();
            Assert.Equal(0,reader.GetInt32(0));Assert.Equal(0,reader.GetInt32(1));Assert.Equal(0,reader.GetInt32(2));Assert.Equal(100m,reader.GetDecimal(3));
        }
        finally
        {
            await using var cleanup=new SqlCommand("""
                DELETE accounting.VoucherDraftLines WHERE DocumentId IN(@Id,@Copy);
                DELETE accounting.VoucherDrafts WHERE DocumentId IN(@Id,@Copy) AND BusinessId=@BusinessId;
                DELETE dbo.PayableTransactions WHERE PayableId=@Position;
                DELETE dbo.Payables WHERE PayableId=@Position AND BusinessId=@BusinessId;
                DELETE dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Origin AND TenantId=@TenantId;
                DELETE dbo.AccountingPostingJobs WHERE SourceDocumentId=@Origin AND TenantId=@TenantId;
                """,connection);
            cleanup.Parameters.AddWithValue("@Id",id);cleanup.Parameters.AddWithValue("@Copy",copyId);cleanup.Parameters.AddWithValue("@Position",positionId);
            cleanup.Parameters.AddWithValue("@Origin",originId);cleanup.Parameters.AddWithValue("@BusinessId",fixture.BusinessId);cleanup.Parameters.AddWithValue("@TenantId",fixture.TenantId);
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
