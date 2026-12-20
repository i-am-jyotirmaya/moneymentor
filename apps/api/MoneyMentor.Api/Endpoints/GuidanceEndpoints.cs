using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Guidance;
using MoneyMentor.Application.Households;

namespace MoneyMentor.Api.Endpoints;

public static class GuidanceEndpoints
{
    public static void MapGuidanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/guidance", async (HttpContext http, GuidanceRequest request,
            IAppUserProfileService users, IGuidanceService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var identity = AppUserIdentityFactory.FromPrincipal(http.User);
            if (identity == null) return Results.Unauthorized();
            var user = http.Features.Get<AppUserContext>() ?? await users.ResolveAsync(identity, ct);
            try { return Results.Ok(await service.HandleAsync(user, request, ct)); }
            catch (GuidanceException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (HouseholdNotFoundException) { return Results.NotFound(); }
            catch (HouseholdWriteForbiddenException) { return Results.Forbid(); }
        }).RequireAuthorization().WithTags("Personal guidance").Produces<GuidanceView>();
    }
}
