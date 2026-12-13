using Auraly.Application.Catalog;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Contracts.Catalog;

namespace Auraly.Api;

public static class FinancialConceptsApi
{
    public static IEndpointRouteBuilder MapFinancialConceptsApi(this IEndpointRouteBuilder endpoints)
    {
        var group=endpoints.MapGroup("/api/commerce/v1/financial-concepts").RequireAuthorization();
        group.MapGet("/",async(HttpContext context,[AsParameters] FinancialConceptQuery query,FinancialConceptService service,CancellationToken token)=>
        {
            try{return Results.Ok(await service.ListAsync(context.User.ToCatalogUserIdentity(),query,token));}
            catch(CatalogForbiddenException error){return Results.Problem(error.Message,statusCode:403);}
            catch(CatalogValidationException error){return Results.Problem(error.Message,statusCode:400);}
        });
        group.MapPut("/{conceptId:guid}",async(HttpContext context,Guid conceptId,SaveFinancialConceptRequest request,
            [AsParameters] FinancialConceptQuery query,FinancialConceptService service,IPosSynchronizationOutboxDispatcher sync,CancellationToken token)=>
        {
            if(conceptId!=request.FinancialConceptId)return Results.Problem("La identidad no coincide.",statusCode:400);
            try
            {
                var user=context.User.ToCatalogUserIdentity();
                var saved=await service.SaveAsync(user,request,query,token);
                if(saved.NotifyCashRegisters)
                    await sync.DispatchTenantPendingAsync(user.TenantId,CancellationToken.None);
                return Results.Ok(saved);
            }
            catch(CatalogForbiddenException error){return Results.Problem(error.Message,statusCode:403);}
            catch(CatalogValidationException error){return Results.Problem(error.Message,statusCode:400);}
            catch(CatalogConflictException error){return Results.Problem(error.Message,statusCode:409);}
        });
        return endpoints;
    }
}
