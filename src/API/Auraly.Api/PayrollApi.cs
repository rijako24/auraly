using System.Security.Claims;
using Auraly.Commerce.Payroll.Application;
using Auraly.Commerce.Payroll.Contracts;

namespace Auraly.Api;

public static class PayrollApi
{
    public static IEndpointRouteBuilder MapPayrollApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/commerce/v1/payroll")
            .RequireAuthorization("payroll.user");

        group.MapGet("/options", (HttpContext context, PayrollService service,
            CancellationToken ct) => Execute(() => service.GetOptionsAsync(context.User.Identity(), ct)));

        group.MapGet("/institutions/{kind}", (HttpContext context, string kind, int? page, int? pageSize,
            string? search, bool? isActive, PayrollService service, CancellationToken ct) =>
            Execute(() => service.PageInstitutionsAsync(context.User.Identity(), kind, page ?? 1, pageSize ?? 20, search, isActive, ct)));

        group.MapGet("/institutions/{kind}/identity", (HttpContext context, string kind, string nit,
            PayrollService service, CancellationToken ct) =>
            Execute(() => service.FindInstitutionIdentityAsync(context.User.Identity(), kind, nit, ct)));

        group.MapPost("/institutions/{kind}", (HttpContext context, string kind,
            RegisterPayrollInstitutionRequest request, PayrollService service, CancellationToken ct) =>
            Execute(() => service.RegisterInstitutionAsync(context.User.Identity(), kind, request, ct)));

        group.MapPut("/institutions/{kind}/{partyId:guid}", (HttpContext context, string kind, Guid partyId,
            SavePayrollInstitutionRequest request, PayrollService service, CancellationToken ct) =>
            Execute(() => service.SaveInstitutionAsync(context.User.Identity(), kind, partyId, request, ct)));

        group.MapGet("/profiles",(HttpContext context,int? page,int? pageSize,string? search,bool? isActive,string? sortBy,string? sortDirection,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.PageProfilesAsync(context.User.Identity(),page??1,pageSize??20,search,isActive,ct,sortBy,sortDirection)));
        group.MapGet("/profiles/{id:guid}",(HttpContext context,Guid id,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.GetProfileAsync(context.User.Identity(),id,ct)));
        group.MapGet("/profiles/{id:guid}/rule-sets",(HttpContext context,Guid id,int? page,int? pageSize,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.PageProfileRuleSetsAsync(context.User.Identity(),id,page??1,pageSize??20,ct)));
        group.MapPut("/profiles/{id:guid}",(HttpContext context,Guid id,SavePayrollProfileRequest request,PayrollService service,CancellationToken ct)=>
            id!=request.ProfileId?Task.FromResult<IResult>(Results.BadRequest()):Execute(()=>service.SaveProfileAsync(context.User.Identity(),request,ct)));

        group.MapGet("/employments", (HttpContext context, int? page, int? pageSize,
            string? search, bool? isActive, Guid? employmentId,Guid? partyId, PayrollService service,
            CancellationToken ct) => Execute(() => service.PageEmploymentsAsync(
                context.User.Identity(), page ?? 1, pageSize ?? 30, search, isActive,
                employmentId, ct,partyId)));

        group.MapGet("/reports/definitions", (HttpContext context,
            PayrollReportingService service, CancellationToken ct) =>
            Execute(() => service.ListDefinitionsAsync(context.User.Identity(), ct)));

        group.MapGet("/reports/{code}", (HttpContext context, string code,
            DateOnly from, DateOnly to, Guid? partyId,Guid? employeeResultId,
            PayrollReportingService service, CancellationToken ct) =>
            Execute(() => service.RunAsync(context.User.Identity(), code,
                from, to, partyId, ct,employeeResultId)));

        group.MapPut("/settings", (HttpContext context, SavePayrollSettingsRequest request,
            PayrollService service, CancellationToken ct) =>
            Execute(() => service.SaveSettingsAsync(context.User.Identity(), request, ct)));

        group.MapPut("/electronic-configuration", (HttpContext context,
            SaveElectronicPayrollConfigurationRequest request,
            PayrollService service, CancellationToken ct) =>
            Execute(() => service.SaveElectronicConfigurationAsync(
                context.User.Identity(), request, ct)));

        group.MapPut("/employments/{id:guid}", (HttpContext context, Guid id,
            SavePayrollEmploymentRequest request, PayrollService service, CancellationToken ct) =>
            id != request.EmploymentId ? Task.FromResult<IResult>(Results.BadRequest()) :
            Execute(() => service.SaveEmploymentAsync(context.User.Identity(), request, ct)));

        group.MapPut("/concepts/{id:guid}", (HttpContext context, Guid id,
            SavePayrollConceptRequest request, PayrollService service, CancellationToken ct) =>
            id != request.ConceptId ? Task.FromResult<IResult>(Results.BadRequest()) :
            Execute(() => service.SaveConceptAsync(context.User.Identity(), request, ct)));

        group.MapPut("/rule-sets/{id:guid}", (HttpContext context, Guid id,
            SavePayrollRuleSetRequest request, PayrollService service, CancellationToken ct) =>
            id != request.RuleSetId ? Task.FromResult<IResult>(Results.BadRequest()) :
            Execute(() => service.SaveRuleSetAsync(context.User.Identity(), request, ct)));

        group.MapPost("/rule-sets/{id:guid}/approve", (HttpContext context, Guid id,
            PayrollVersionRequest request, PayrollService service, CancellationToken ct) =>
            Execute(() => service.ApproveRuleSetAsync(context.User.Identity(), id, request.RowVersion, ct)));

        group.MapPost("/rule-sets/{id:guid}/retire", (HttpContext context, Guid id,
            PayrollVersionRequest request, PayrollService service, CancellationToken ct) =>
            Execute(() => service.RetireRuleSetAsync(context.User.Identity(), id, request.RowVersion, ct)));

        group.MapPut("/deduction-agreements/{id:guid}", (HttpContext context, Guid id,
            SavePayrollDeductionAgreementRequest request, PayrollService service, CancellationToken ct) =>
            id != request.DeductionAgreementId ? Task.FromResult<IResult>(Results.BadRequest()) :
            Execute(() => service.SaveDeductionAgreementAsync(context.User.Identity(), request, ct)));

        group.MapPost("/novelties", async (HttpContext context, SavePayrollNoveltyRequest request,
            PayrollService service, CancellationToken ct) =>
        {
            try
            {
                if (request.RowVersion is not null) return Results.BadRequest();
                var result = await service.SaveNoveltyAsync(context.User.Identity(), request, ct);
                return Results.Created($"/api/commerce/v1/payroll/novelties/{request.NoveltyId:D}", result);
            }
            catch (Exception error) { return Problem(error); }
        });

        group.MapPut("/novelties/{id:guid}", (HttpContext context, Guid id,
            SavePayrollNoveltyRequest request, PayrollService service, CancellationToken ct) =>
            id != request.NoveltyId || request.RowVersion is null
                ? Task.FromResult<IResult>(Results.BadRequest())
                : Execute(() => service.SaveNoveltyAsync(context.User.Identity(), request, ct)));

        group.MapPost("/novelties/{id:guid}/void", (HttpContext context, Guid id,
            PayrollVersionRequest request, PayrollService service, CancellationToken ct) =>
            Execute(() => service.VoidNoveltyAsync(context.User.Identity(), id, request.RowVersion, ct)));

        group.MapGet("/contribution-payments", (HttpContext context,DateOnly period,int? page,PayrollService service,CancellationToken ct) =>
            Execute(() => service.GetContributionWorkspaceAsync(context.User.Identity(),period,page??1,ct)));
        group.MapPost("/contribution-payments", (HttpContext context,PayPayrollContributionsRequest request,PayrollService service,CancellationToken ct) =>
            Execute(() => service.PayContributionsAsync(context.User.Identity(),request,ct)));

        group.MapPost("/payments", (HttpContext context,
            CreatePayrollPaymentBatchRequest request, PayrollService service,
            CancellationToken ct) =>
            ExecuteCreated(() => service.CreatePaymentBatchAsync(
                context.User.Identity(), request, ct),
                value => $"/api/commerce/v1/payroll/payments/{value.PaymentBatchId:D}"));

        group.MapPost("/runs", (HttpContext context, CreatePayrollRunRequest request,
            PayrollService service, CancellationToken ct) =>
            ExecuteCreated(() => service.CreateRunAsync(context.User.Identity(), request, ct),
                value => $"/api/commerce/v1/payroll/runs/{value.PayrollRunId:D}"));

        group.MapGet("/runs", (HttpContext context,int? page,int? pageSize,string? status,string? kind,string? search,Guid? runId,DateOnly? paymentFrom,DateOnly? paymentTo,string? workerSearch,PayrollService service,
            CancellationToken ct) => Execute(() => service.PageRunsAsync(context.User.Identity(),page??1,pageSize??20,status,kind,search,ct,new(runId,paymentFrom,paymentTo,workerSearch))));

        group.MapGet("/deduction-agreements",(HttpContext context,int? page,int? pageSize,Guid? employmentId,Guid? conceptId,bool? active,string? search,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.PageAgreementsAsync(context.User.Identity(),page??1,pageSize??20,employmentId,conceptId,active,search,ct)));
        group.MapGet("/payments",(HttpContext context,int? page,int? pageSize,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.PagePaymentsAsync(context.User.Identity(),page??1,pageSize??20,ct)));
        group.MapGet("/payments/{id:guid}/employees",(HttpContext context,Guid id,int? page,int? pageSize,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.PagePaymentEmployeesAsync(context.User.Identity(),id,page??1,pageSize??20,ct)));
        group.MapGet("/electronic-periods",(HttpContext context,int? page,int? pageSize,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.PageElectronicPeriodsAsync(context.User.Identity(),page??1,pageSize??20,ct)));
        group.MapGet("/electronic-periods/{id:guid}/documents",(HttpContext context,Guid id,int? page,int? pageSize,PayrollService service,CancellationToken ct)=>
            Execute(()=>service.PageElectronicDocumentsAsync(context.User.Identity(),id,page??1,pageSize??20,ct)));

        group.MapGet("/calculated-employees",(HttpContext context,int? page,int? pageSize,DateOnly from,DateOnly to,string? search,Guid? runId,
            PayrollService service,CancellationToken ct)=>Execute(()=>service.PageCalculatedEmployeesAsync(context.User.Identity(),page??1,pageSize??20,from,to,search,ct,runId)));

        group.MapGet("/runs/{id:guid}", (HttpContext context, Guid id,Guid? employmentId,
            PayrollService service, CancellationToken ct) =>
            Execute(() => service.GetRunAsync(context.User.Identity(), id, ct,employmentId)));

        group.MapPost("/runs/{id:guid}/calculate", (HttpContext context, Guid id,
            CalculatePayrollRunRequest? request, PayrollService service, CancellationToken ct) =>
            Execute(() => service.CalculateRunAsync(context.User.Identity(), id, request ?? new(), ct)));

        group.MapGet("/runs/{id:guid}/employments", (HttpContext context, Guid id,
            int? page, int? pageSize, string? search, string? contractNumber, string? sortBy,
            string? sortDirection, Guid? costCenterId, string? workSite, PayrollService service, CancellationToken ct) =>
            Execute(() => service.PageRunEmploymentsAsync(context.User.Identity(), id,
                page ?? 1, pageSize ?? 50, search, ct, new(contractNumber, sortBy ?? "employeeName", sortDirection ?? "asc",costCenterId,workSite))));

        group.MapPost("/runs/{id:guid}/approve", (HttpContext context, Guid id,
            PayrollVersionRequest request, PayrollService service, CancellationToken ct) =>
            ExecuteAccepted(() => service.ApproveRunAsync(context.User.Identity(), id,
                context.Request.Headers["Idempotency-Key"].ToString(), request.RowVersion, ct),
                id));

        group.MapPost("/electronic-periods", (HttpContext context,
            GenerateElectronicPayrollPeriodRequest request,
            PayrollService service, CancellationToken ct) =>
            ExecuteCreated(
                () => service.GenerateElectronicPeriodAsync(
                    context.User.Identity(), request, ct),
                value => $"/api/commerce/v1/payroll/electronic-periods/{value.ElectronicPeriodId:D}"));

        return endpoints;
    }

    private static async Task<IResult> Execute<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (Exception error) { return Problem(error); }
    }

    private static async Task<IResult> ExecuteCreated<T>(Func<Task<T>> action, Func<T, string> location)
    {
        try { var value = await action(); return Results.Created(location(value), value); }
        catch (Exception error) { return Problem(error); }
    }

    private static async Task<IResult> ExecuteAccepted<T>(Func<Task<T>> action, Guid id)
    {
        try { return Results.Accepted($"/api/commerce/v1/payroll/runs/{id:D}", await action()); }
        catch (Exception error) { return Problem(error); }
    }

    private static IResult Problem(Exception error) => error switch
    {
        PayrollForbiddenException => Results.Problem(error.Message, statusCode: StatusCodes.Status403Forbidden),
        PayrollValidationException => Results.Problem(error.Message, statusCode: StatusCodes.Status400BadRequest),
        PayrollConflictException => Results.Problem(error.Message, statusCode: StatusCodes.Status409Conflict),
        PayrollNotFoundException => Results.Problem(error.Message, statusCode: StatusCodes.Status404NotFound),
        _ => throw error
    };

    private static PayrollUserIdentity Identity(this ClaimsPrincipal principal) => new(
        Required(principal, ClaimTypes.NameIdentifier),
        Required(principal, "tenant_id"),
        Required(principal, "business_id"),
        principal.FindAll("permission").Select(claim => claim.Value)
            .ToHashSet(StringComparer.Ordinal));

    private static Guid Required(ClaimsPrincipal principal, string type) =>
        Guid.TryParse(principal.FindFirstValue(type), out var value) ? value :
            throw new PayrollForbiddenException($"Falta el claim '{type}'.");
}

public sealed record PayrollVersionRequest(byte[] RowVersion);
