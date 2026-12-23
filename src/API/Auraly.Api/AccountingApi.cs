using System.Security.Claims;
using Auraly.Application.WorkSessions;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Payables;
using Auraly.Contracts.Receivables;
using Azure.Messaging.ServiceBus;

namespace Auraly.Api;

public static class AccountingApi
{
    public static IEndpointRouteBuilder MapAccountingApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/commerce/v1/accounting/open-positions/selection", async (HttpContext context,
            AccountingOpenPositionSelectionRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.OpenPositionsAsync(context.User.ToAccountingIdentity(),
                new(request.SubledgerKind, 1, request.SubledgerIds?.Count ?? 0,
                    CounterpartyRoleId: request.CounterpartyRoleId, EffectiveOn: request.EffectiveOn,
                    SubledgerIds: request.SubledgerIds ?? []), token), Results.Ok))
            .RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/open-positions", async (HttpContext context,
            string? subledgerKind, int? page, int? pageSize, Guid? partyId, Guid? accountId,
            string? search, DateOnly? dueFrom, DateOnly? dueTo, Guid? subledgerId, Guid? counterpartyRoleId, bool? manualSupportOnly, DateOnly? effectiveOn, string? voucherTypeCode, bool? advancesOnly,
            Guid? editingDisbursementId, Guid? editingPaymentVersionId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.OpenPositionsAsync(context.User.ToAccountingIdentity(),
                new(subledgerKind ?? AccountingSubledgerKinds.Payable, page ?? 1, pageSize ?? 25,
                    partyId, accountId, search, dueFrom, dueTo, subledgerId, counterpartyRoleId, manualSupportOnly == true, effectiveOn, voucherTypeCode,
                    AdvancesOnly: advancesOnly == true, EditingPaymentVersionId: editingPaymentVersionId ?? editingDisbursementId), token), Results.Ok))
            .RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/account-options", async (HttpContext context,
            int? page, int? pageSize, string? search, bool? expenseOnly, Guid? accountId, bool? liabilityOnly, bool? assetOnly,
            string? paymentType, Guid? paymentBankId, string? category, string? financialFunction,
            AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.AccountOptionsAsync(context.User.ToAccountingIdentity(),
                new(page ?? 1, pageSize ?? 10, search, expenseOnly == true, accountId,
                    LiabilityOnly: liabilityOnly == true, AssetOnly: assetOnly == true,
                    PaymentType: paymentType, PaymentBankId: paymentBankId, Category: category, FinancialFunction: financialFunction), token), Results.Ok))
            .RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/readiness", async (HttpContext context, DateOnly? effectiveFrom, string? openingBalanceMode, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetReadinessAsync(context.User.ToAccountingIdentity(), effectiveFrom, openingBalanceMode, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/activate", async (HttpContext context, ActivateAccountingRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ActivateAsync(context.User.ToAccountingIdentity(), request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/opening-balances", async (HttpContext context, DateOnly effectiveOn, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetOpeningBalanceAsync(context.User.ToAccountingIdentity(), effectiveOn, token),
                value => value is null ? Results.Text("null", "application/json") : Results.Ok(value))).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/opening-balances", async (HttpContext context, SaveAccountingOpeningBalanceRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.SaveOpeningBalanceAsync(context.User.ToAccountingIdentity(), request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/opening-balances/{batchId:guid}/approve", async (HttpContext context, Guid batchId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ApproveOpeningBalanceAsync(context.User.ToAccountingIdentity(), batchId, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/account-adjustments", async (HttpContext context, ConfirmAccountAdjustmentRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ConfirmAccountAdjustmentAsync(context.User.ToAccountingIdentity(), request, token), value => Results.Accepted($"/api/commerce/v1/accounting/entries/by-document/{value.DocumentId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/vouchers", async (HttpContext context, ConfirmManualAccountingVoucherRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ConfirmManualVoucherAsync(context.User.ToAccountingIdentity(), request, token), value => Results.Accepted($"/api/commerce/v1/accounting/entries/by-document/{value.DocumentId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/vouchers/{documentId:guid}/cancel", async (HttpContext context,
            Guid documentId, CancelManualAccountingVoucherRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CancelJournalVoucherAsync(context.User.ToAccountingIdentity(), documentId, request, token),
                value => Results.Accepted($"/api/commerce/v1/accounting/entries/by-document/{value.DocumentId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/manual/vouchers/{documentId:guid}/edit-availability", async (HttpContext context,
            Guid documentId, Guid versionId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ValidateVoucherEditAsync(context.User.ToAccountingIdentity(), documentId, versionId, token),
                Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/vouchers/{documentId:guid}/correction", async (HttpContext context,
            Guid documentId, CorrectJournalVoucherRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CorrectJournalVoucherAsync(context.User.ToAccountingIdentity(), documentId, request, token),
                value => Results.Accepted($"/api/commerce/v1/accounting/entries/by-document/{value.DocumentId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/disbursements/{documentId:guid}/correction", async (HttpContext context,
            Guid documentId, CorrectVoucherPaymentRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CorrectVoucherPaymentAsync(context.User.ToAccountingIdentity(), documentId, request, payable: true, token),
                value => Results.Accepted($"/api/commerce/v1/accounting/entries/by-document/{value.DocumentId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/receipts/{documentId:guid}/correction", async (HttpContext context,
            Guid documentId, CorrectVoucherPaymentRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CorrectVoucherPaymentAsync(context.User.ToAccountingIdentity(), documentId, request, payable: false, token),
                value => Results.Accepted($"/api/commerce/v1/accounting/entries/by-document/{value.DocumentId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/manual/receipts/{paymentId:guid}/allocation-correction", async (HttpContext context,
            Guid paymentId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetReceiptReallocationCaptureAsync(context.User.ToAccountingIdentity(), paymentId, token),
                value => value is null ? Results.NotFound() : Results.Ok(value))).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/receipts/{paymentId:guid}/allocation-correction", async (HttpContext context,
            Guid paymentId, ReceiptAllocationCorrectionRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ReallocateReceiptAsync(context.User.ToAccountingIdentity(), paymentId, request, token),
                value => Results.Accepted($"/api/commerce/v1/accounting/entries/by-document/{value.DocumentId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/fiscal-preview", async (HttpContext context, ConfirmManualAccountingVoucherRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.PreviewFiscalVoucherAsync(context.User.ToAccountingIdentity(), request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/support-cancellation-capture", async (HttpContext context,
            Guid payableId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetSupportCancellationCaptureAsync(context.User.ToAccountingIdentity(), payableId, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/documents/{documentId:guid}/clone", async (HttpContext context, Guid documentId, CloneVoucherDraftRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CloneVoucherDraftAsync(context.User.ToAccountingIdentity(), documentId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/unapplication-capture", async (HttpContext context, string subledgerKind,
            Guid subledgerId, Guid transactionId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () => {
                var value = await service.GetUnapplicationCaptureAsync(context.User.ToAccountingIdentity(), subledgerKind, subledgerId, transactionId, token);
                return value is null ? Results.Problem("No se preparó la desaplicación: el movimiento no está aplicado o no pertenece a esta obligación y sede. Su historial original se conserva.", statusCode: 404) : Results.Ok(value);
            })).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/payment-correction-capture", async (HttpContext context,
            string subledgerKind, Guid paymentId, string? correctionKind, AccountingService service, CancellationToken token) =>
            correctionKind is not (null or "AnnulRegistration")
            ? Results.Problem("La devolución separada ya no está disponible. Anula el pago o recaudo desde su historial.", statusCode: 400)
            : await ExecuteAsync(async () => {
                var value = await service.GetPaymentCorrectionCaptureAsync(context.User.ToAccountingIdentity(),
                    subledgerKind, paymentId, token);
                return value is null ? Results.Problem("El pago no tiene aplicaciones contabilizadas en esta empresa.", statusCode: 404) : Results.Ok(value);
            })).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/manual/drafts/{documentId:guid}", async (HttpContext context, Guid documentId, SaveVoucherDraftRequest request, AccountingService service, CancellationToken token) =>
            documentId != request.DocumentId ? Results.BadRequest() :
                await ExecuteAsync(() => service.SaveVoucherDraftAsync(context.User.ToAccountingIdentity(), request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/manual/drafts/{documentId:guid}", async (HttpContext context, Guid documentId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () => {
                var value = await service.GetVoucherDraftAsync(context.User.ToAccountingIdentity(), documentId, token);
                return value is null ? Results.NotFound() : Results.Ok(value);
            })).RequireAuthorization("accounting.user");
        endpoints.MapDelete("/api/commerce/v1/accounting/manual/drafts/{documentId:guid}", async (HttpContext context,
            Guid documentId, string rowVersion, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () => {
                var deleted = await service.DeleteVoucherDraftAsync(context.User.ToAccountingIdentity(), documentId, rowVersion, token);
                return deleted ? Results.Ok(new { deleted = true }) : Results.NotFound();
            })).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/manual/drafts/{documentId:guid}/send", async (HttpContext context, Guid documentId, SendVoucherDraftRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.SendVoucherDraftAsync(context.User.ToAccountingIdentity(), documentId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/accounts", async (HttpContext context, int? page, int? pageSize, string? search, string? financialFunction, AccountingService service, CancellationToken token) =>
            page.HasValue || pageSize.HasValue || search is not null || financialFunction is not null
                ? await ExecuteAsync(() => service.AccountOptionsAsync(context.User.ToAccountingIdentity(),
                    new(page ?? 1, pageSize ?? 25, search, IncludeStructural: true, IncludeInactive: true, FinancialFunction: financialFunction), token), Results.Ok)
                : await ExecuteAsync(() => service.ListAccountsAsync(context.User.ToAccountingIdentity(), token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/bank-account-options",async (HttpContext context,int? page,int? pageSize,string? search,AccountingService service,CancellationToken token)=>
            await ExecuteAsync(()=>service.PageBankAccountOptionsAsync(context.User.ToAccountingIdentity(),page??1,pageSize??20,search,token),Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/bank-accounts", async (HttpContext context, bool? includeInactive, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListBankAccountsAsync(context.User.ToAccountingIdentity(), includeInactive == true, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/pos/v1/accounting/settlement-configuration", async (HttpContext context, AccountingService service, Auraly.Application.Catalog.PaymentMethodService forms, CancellationToken token) =>
            await ExecuteAsync(() => SettlementConfigurationAsync(service,forms,
                context.User.ToPosDeviceIdentity().TenantId, token), Results.Ok)).RequireAuthorization("pos.enrolled");
        endpoints.MapGet("/api/commerce/v1/pos/settlement-configuration", async (HttpContext context, AccountingService service, Auraly.Application.Catalog.PaymentMethodService forms, CancellationToken token) =>
            await ExecuteAsync(() => SettlementConfigurationAsync(service,forms,
                context.User.ToAccountingIdentity().TenantId, token), Results.Ok)).RequireAuthorization();
        endpoints.MapGet("/api/commerce/v1/accounting/settlement-configuration", async (HttpContext context, AccountingService service, Auraly.Application.Catalog.PaymentMethodService forms, CancellationToken token) =>
            await ExecuteAsync(() => SettlementConfigurationAsync(service,forms,
                context.User.ToAccountingIdentity().TenantId, token), Results.Ok))
            .RequireAuthorization(policy => policy.RequireAssertion(context =>
                context.User.HasClaim("permission", AccountingPermissionCodes.Read) ||
                context.User.HasClaim("permission", ReceivablesPermissionCodes.RegisterPayment) ||
                context.User.HasClaim("permission", PayablesPermissionCodes.RegisterPayment)));
        endpoints.MapPut("/api/commerce/v1/accounting/bank-accounts/{bankAccountId:guid}", async (HttpContext context, Guid bankAccountId, SaveBankAccountRequest request, AccountingService service, CancellationToken token) =>
            bankAccountId != request.BankAccountId
                ? Results.Problem("La cuenta bancaria de la ruta no coincide con la solicitud.", statusCode: 400)
                : await ExecuteAsync(() => service.SaveBankAccountAsync(context.User.ToAccountingIdentity(), request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/bank-reconciliations", async (HttpContext context, [AsParameters] BankReconciliationQuery query, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListBankReconciliationsAsync(context.User.ToAccountingIdentity(), query, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/bank-reconciliations/{reconciliationId:guid}", async (HttpContext context, Guid reconciliationId, [AsParameters] BankReconciliationDetailQuery query, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                var value = await service.GetBankReconciliationAsync(context.User.ToAccountingIdentity(), reconciliationId, query, token);
                return value is null ? Results.NotFound() : Results.Ok(value);
            })).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/bank-reconciliations", async (HttpContext context, ImportBankReconciliationRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ImportBankReconciliationAsync(context.User.ToAccountingIdentity(), request, token), value => Results.Created($"/api/commerce/v1/accounting/bank-reconciliations/{value.Summary.ReconciliationId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/bank-reconciliations/{reconciliationId:guid}/allocations", async (HttpContext context, Guid reconciliationId, CreateBankReconciliationAllocationRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.AllocateBankReconciliationAsync(context.User.ToAccountingIdentity(), reconciliationId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/bank-reconciliations/{reconciliationId:guid}/allocations/{matchId:guid}/reverse", async (HttpContext context, Guid reconciliationId, Guid matchId, ReverseBankReconciliationAllocationRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ReverseBankReconciliationAllocationAsync(context.User.ToAccountingIdentity(), reconciliationId, matchId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/bank-reconciliations/{reconciliationId:guid}/close", async (HttpContext context, Guid reconciliationId, ChangeBankReconciliationStatusRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CloseBankReconciliationAsync(context.User.ToAccountingIdentity(), reconciliationId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/bank-reconciliations/{reconciliationId:guid}/reopen", async (HttpContext context, Guid reconciliationId, ChangeBankReconciliationStatusRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ReopenBankReconciliationAsync(context.User.ToAccountingIdentity(), reconciliationId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/cost-centers", async (HttpContext context,
            string? search, bool? isActive, Guid? costCenterId, int? page, int? pageSize,
            string? sortBy, string? sortDirection, Guid[]? ids, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListCostCentersAsync(context.User.ToAccountingIdentity(),
                new(search,isActive,costCenterId,page ?? 1,pageSize ?? 50,sortBy ?? "code",sortDirection ?? "asc",ids is { Length: > 0 } ? ids : null),token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/pos/v1/accounting/cost-centers", async (HttpContext context,
            string? search, bool? isActive, Guid? costCenterId, int? page, int? pageSize,
            string? sortBy, string? sortDirection, Guid[]? ids,
            AccountingService service, WorkSessionService sessions, IUserService users, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                var actor=await PosPortfolioDeviceContext.RequireAsync(context,sessions,users,token);
                if (!actor.Permissions.Contains(Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCreate))
                    throw new AccountingForbiddenException("No tienes permiso para configurar el centro de costo de facturación.");
                return Results.Ok(await service.ListCostCentersAsync(
                    new(actor.UserId,actor.TenantId,actor.BusinessId,actor.Permissions),
                    new(search,isActive,costCenterId,page??1,pageSize??50,sortBy??"code",sortDirection??"asc",ids is {Length:>0}?ids:null),token));
            })).RequireAuthorization("pos.enrolled");
        endpoints.MapGet("/api/commerce/v1/accounting/periods", async (HttpContext context, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListPeriodsAsync(context.User.ToAccountingIdentity(), token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/account-mappings", async (HttpContext context, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListMappingsAsync(context.User.ToAccountingIdentity(), token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/category-definitions", async (HttpContext context, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListCategoryDefinitionsAsync(context.User.ToAccountingIdentity(), token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/defaults", async (HttpContext context, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.EnsureDefaultsAsync(context.User.ToAccountingIdentity(), token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/accounts", async (HttpContext context, CreateAccountingAccountRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CreateAccountAsync(context.User.ToAccountingIdentity(), request, token), value => Results.Created($"/api/commerce/v1/accounting/accounts/{value.AccountId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/accounts/{accountId:guid}", async (HttpContext context, Guid accountId, UpdateAccountingAccountRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.UpdateAccountAsync(context.User.ToAccountingIdentity(), accountId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/cost-centers", async (HttpContext context, CreateCostCenterRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CreateCostCenterAsync(context.User.ToAccountingIdentity(), request, token), value => Results.Created($"/api/commerce/v1/accounting/cost-centers/{value.CostCenterId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/cost-centers/{costCenterId:guid}", async (HttpContext context, Guid costCenterId, UpdateCostCenterRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.UpdateCostCenterAsync(context.User.ToAccountingIdentity(), costCenterId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/cost-centers/{costCenterId:guid}/status", async (HttpContext context, Guid costCenterId, SetAccountingCostCenterStatusRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.SetCostCenterStatusAsync(context.User.ToAccountingIdentity(), costCenterId, request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/periods", async (HttpContext context, CreateAccountingPeriodRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.CreatePeriodAsync(context.User.ToAccountingIdentity(), request, token), value => Results.Created($"/api/commerce/v1/accounting/periods/{value.PeriodId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/account-mappings", async (HttpContext context, SetAccountMappingRequest request, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                await service.SetMappingAsync(context.User.ToAccountingIdentity(), request, token);
                return true;
            }, _ => Results.NoContent())).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/periods/{periodId:guid}/close", async (HttpContext context, Guid periodId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                await service.ClosePeriodAsync(context.User.ToAccountingIdentity(), periodId, token);
                return true;
            }, _ => Results.NoContent())).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/postings/{documentId:guid}/retry", async (HttpContext context, Guid documentId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                try
                {
                    var value = await service.RetryPostingAsync(context.User.ToAccountingIdentity(), documentId, token);
                    if (value is null) return Results.NotFound();
                    return value.RetryQueued
                        ? Results.Accepted($"/api/commerce/v1/accounting/postings/by-document/{documentId:D}", value)
                        : Results.Ok(value);
                }
                catch (Exception error) when (error is ServiceBusException or TimeoutException
                    or RabbitMQ.Client.Exceptions.BrokerUnreachableException)
                {
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AccountingApi))
                        .LogWarning(error, "The accounting retry publication for document {DocumentId} was not confirmed.", documentId);
                    return Results.Problem("No se pudo confirmar el envío del reintento contable. Consulta el estado antes de reintentar.", statusCode: 503);
                }
            })).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/entries/by-document/{documentId:guid}", async (HttpContext context, Guid documentId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                var value = await service.GetEntryAsync(context.User.ToAccountingIdentity(), documentId, token);
                return value is null ? Results.NotFound() : Results.Ok(value);
            })).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/trial-balance", async (HttpContext context, DateOnly from, DateOnly to, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetTrialBalanceAsync(context.User.ToAccountingIdentity(), from, to, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/account-movements", async (HttpContext context,
            string? accountCode, DateOnly from, DateOnly to, Guid? costCenterId, Guid? partyId,
            string? accountFrom, string? accountTo, string? accountRootCode, int? page, int? pageSize,
            AccountingService service, CancellationToken token) =>
            page.HasValue || pageSize.HasValue || partyId.HasValue || accountFrom is not null || accountTo is not null || accountRootCode is not null
                ? await ExecuteAsync(() => service.GetAccountMovementsPageAsync(context.User.ToAccountingIdentity(),
                    new(from,to,page??1,pageSize??50,accountFrom,accountTo,partyId,costCenterId,accountRootCode??accountCode),token),Results.Ok)
                : await ExecuteAsync(() => service.GetAccountMovementsAsync(context.User.ToAccountingIdentity(),
                    accountCode??string.Empty,from,to,token,costCenterId),Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/journal", async (HttpContext context, DateOnly from, DateOnly to, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetJournalAsync(context.User.ToAccountingIdentity(), from, to, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/account-movements/print", async (HttpContext context,
            DateOnly from, DateOnly to, Guid? costCenterId, Guid? partyId, string? accountFrom, string? accountTo, string? accountRootCode,
            AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetAccountMovementReportAsync(context.User.ToAccountingIdentity(),
                new(from,to,AccountFrom:accountFrom,AccountTo:accountTo,PartyId:partyId,CostCenterId:costCenterId,AccountRootCode:accountRootCode),token),Results.Ok))
            .RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/general-ledger", async (HttpContext context, DateOnly from, DateOnly to, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetGeneralLedgerAsync(context.User.ToAccountingIdentity(), from, to, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/balance-sheet", async (HttpContext context, DateOnly asOf, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetBalanceSheetAsync(context.User.ToAccountingIdentity(), asOf, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/income-statement", async (HttpContext context, DateOnly from, DateOnly to, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetIncomeStatementAsync(context.User.ToAccountingIdentity(), from, to, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/exceptions", async (HttpContext context, DateOnly from, DateOnly to, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GetExceptionsAsync(context.User.ToAccountingIdentity(), from, to, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/documents", async (HttpContext context,
            DateOnly from, DateOnly to, string? documentType, string? status, string? search, Guid? partyId, string? voucherTypeCode,Guid? financialConceptId,
            int? page, int? pageSize, int? dateRangeVersion, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListDocumentsAsync(context.User.ToAccountingIdentity(),
                from, to, documentType, status, search, page ?? 1, pageSize ?? 25, token, partyId, voucherTypeCode,financialConceptId,dateRangeVersion ?? 1),
                Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/reports/financial-traceability-lines", async (HttpContext context,
            DateOnly from, DateOnly to, string? documentType, string? status, string? search, Guid? partyId, string? voucherTypeCode,Guid? financialConceptId,
            int? page, int? pageSize, int? dateRangeVersion, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListFinancialTraceabilityLinesAsync(context.User.ToAccountingIdentity(),
                from, to, documentType, status, search, page ?? 1, pageSize ?? 250, token, partyId, voucherTypeCode,financialConceptId,dateRangeVersion ?? 1),
                Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/compliance/definitions", async (HttpContext context, short? taxYear, ComplianceReportingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListDefinitionsAsync(context.User.ToAccountingIdentity(), taxYear, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/compliance/mappings", async (HttpContext context, short taxYear, string? formatCode, ComplianceReportingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListMappingsAsync(context.User.ToAccountingIdentity(), taxYear, formatCode, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPut("/api/commerce/v1/accounting/compliance/mappings", async (HttpContext context, SetComplianceConceptMappingRequest request, ComplianceReportingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.SetMappingAsync(context.User.ToAccountingIdentity(), request, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapPost("/api/commerce/v1/accounting/compliance/runs", async (HttpContext context, GenerateComplianceReportRequest request, ComplianceReportingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.GenerateAsync(context.User.ToAccountingIdentity(), request, token), value => Results.Created($"/api/commerce/v1/accounting/compliance/runs/{value.RunId:D}", value))).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/compliance/runs", async (HttpContext context, short? taxYear, ComplianceReportingService service, CancellationToken token) =>
            await ExecuteAsync(() => service.ListRunsAsync(context.User.ToAccountingIdentity(), taxYear, token), Results.Ok)).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/compliance/runs/{runId:guid}/artifact", async (HttpContext context, Guid runId, ComplianceReportingService service, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                var artifact = await service.GetArtifactAsync(context.User.ToAccountingIdentity(), runId, token);
                return artifact is null ? Results.NotFound() : Results.File(artifact.Content, artifact.MediaType, artifact.FileName);
            })).RequireAuthorization("accounting.user");
        endpoints.MapGet("/api/commerce/v1/accounting/postings/by-document/{documentId:guid}", async (HttpContext context, Guid documentId, AccountingService service, CancellationToken token) =>
            await ExecuteAsync(async () =>
            {
                var value = await service.GetPostingAsync(context.User.ToAccountingIdentity(), documentId, token);
                return value is null ? Results.NotFound() : Results.Ok(value);
            })).RequireAuthorization("accounting.user");
        return endpoints;
    }

    private static async Task<PosAccountingSettlementConfiguration> SettlementConfigurationAsync(
        AccountingService accounting, Auraly.Application.Catalog.PaymentMethodService forms,
        Guid tenantId, CancellationToken cancellationToken)
    {
        var configuration=await accounting.GetPosSettlementConfigurationAsync(tenantId,cancellationToken);
        try { return configuration with { PaymentMethods=await forms.GetSnapshotAsync(tenantId,cancellationToken) }; }
        catch(Auraly.Application.Catalog.CatalogValidationException error)
        { throw new AccountingValidationException(error.Message); }
        catch(Auraly.Application.Catalog.CatalogForbiddenException error)
        { throw new AccountingForbiddenException(error.Message); }
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (WorkSessionForbiddenException exception) { return Results.Problem(exception.Message, statusCode: 403); }
        catch (AccountingForbiddenException exception) { return Results.Problem(exception.Message, statusCode: 403); }
        catch (AccountingValidationException exception) { return Results.Problem(exception.Message, statusCode: 400); }
        catch (AccountingConflictException exception) { return Results.Problem(exception.Message, statusCode: 409); }
    }
    private static async Task<IResult> ExecuteAsync<T>(Func<Task<T>> action, Func<T, IResult> success)
    {
        try { return success(await action()); }
        catch (WorkSessionForbiddenException exception) { return Results.Problem(exception.Message, statusCode: 403); }
        catch (AccountingForbiddenException exception) { return Results.Problem(exception.Message, statusCode: 403); }
        catch (AccountingValidationException exception) { return Results.Problem(exception.Message, statusCode: 400); }
        catch (AccountingConflictException exception) { return Results.Problem(exception.Message, statusCode: 409); }
    }
}

public static class AccountingClaimsPrincipalExtensions
{
    public static AccountingUserIdentity ToAccountingIdentity(this ClaimsPrincipal principal) => new(
        RequiredGuid(principal, ClaimTypes.NameIdentifier), RequiredGuid(principal, "tenant_id"), RequiredGuid(principal, "business_id"),
        principal.FindAll("permission").Select(claim => claim.Value).ToHashSet(StringComparer.Ordinal));
    private static Guid RequiredGuid(ClaimsPrincipal principal, string claimType) =>
        Guid.TryParse(principal.FindFirstValue(claimType), out var value) ? value : throw new AccountingForbiddenException($"The authenticated identity lacks claim '{claimType}'.");
}
