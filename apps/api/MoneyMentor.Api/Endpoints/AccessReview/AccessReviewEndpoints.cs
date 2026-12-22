using System.Security.Claims;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Cors;
using MoneyMentor.Application.Registration;
using MoneyMentor.Api.Endpoints.Auth;
using MoneyMentor.Api.Production;
using MoneyMentor.Infrastructure.Auth;

namespace MoneyMentor.Api.Endpoints.AccessReview;

internal static class AccessReviewEndpoints
{
    private const string Dashboard = "/ops/access-requests";
    private const string Api = "/api/admin/access-requests";

    public static void MapAccessReviewEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Only the login shell and static assets are anonymous. No applicant data is embedded.
        endpoints.MapGet(Dashboard + "/{bookmark}", (HttpContext context, string bookmark, AccessReviewOptions options) =>
            options.MatchesBookmark(bookmark) ? Asset(context, "index.html", "text/html; charset=utf-8") : Results.NotFound())
            .AllowAnonymous().WithMetadata(new DisableCorsAttribute()).ExcludeFromDescription();
        endpoints.MapGet(Dashboard + "/dashboard.js", (HttpContext context) => Asset(context, "dashboard.js", "text/javascript; charset=utf-8"))
            .AllowAnonymous().WithMetadata(new DisableCorsAttribute()).ExcludeFromDescription();
        endpoints.MapGet(Dashboard + "/dashboard.css", (HttpContext context) => Asset(context, "dashboard.css", "text/css; charset=utf-8"))
            .AllowAnonymous().WithMetadata(new DisableCorsAttribute()).ExcludeFromDescription();

        var group = endpoints.MapGroup(Api)
            .RequireAuthorization(AccessReviewOptions.OwnerPolicy)
            .WithMetadata(new DisableCorsAttribute())
            .ExcludeFromDescription();

        // Reuse the normal password verifier and login IP quota, but never issue a browser
        // refresh cookie or change the owner's regular web/app session.
        endpoints.MapPost(Api + "/login", LoginAsync)
            .AllowAnonymous().WithMetadata(new DisableCorsAttribute()).ExcludeFromDescription()
            .RequireRateLimiting(RateLimitPolicyNames.Login);
        group.MapPost("/logout", LogoutAsync);
        group.MapGet("", ListAsync);
        group.MapPost("/{id:guid}/{action}", ReviewAsync);
    }

    private static async Task<IResult> LoginAsync(HttpContext context, LoginRequest request,
        AccessReviewOptions options, IAuthManager auth, CancellationToken cancellationToken)
    {
        ProtectResponse(context);
        if (!IsSameOrigin(context)) return Results.StatusCode(403);
        if (EndpointValidation.Validate(request) is not null)
            return Results.Unauthorized();
        var ip = context.Connection.RemoteIpAddress?.ToString();
        var result = await auth.LoginAsync(request, ip, cancellationToken);
        if (!result.Succeeded || result.Value is not { } session)
            return Results.Unauthorized();
        if (!options.IsOwner(session.User.Id) || session.RequiresPrivacyConsent)
        {
            await auth.LogoutAsync(session.RefreshToken, ip, cancellationToken);
            return Results.Unauthorized();
        }

        return Results.Ok(new { session.AccessToken, session.AccessTokenExpiresAt });
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, IAuthRepository repository,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        ProtectResponse(context);
        if (!IsSameOrigin(context)) return Results.StatusCode(403);
        if (!Guid.TryParse(context.User.FindFirstValue("sid"), out var session))
            return Results.Unauthorized();
        await repository.RevokeSessionAsync(session, clock.GetUtcNow(),
            context.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ListAsync(HttpContext context, IMvpAccessService service,
        string? status, long? after, int? limit, CancellationToken cancellationToken)
    {
        ProtectResponse(context);
        if (!IsSameOrigin(context)) return Results.StatusCode(403);
        try
        {
            var page = await service.ListPageAsync(status ?? "pending", after ?? 0, limit ?? 50, cancellationToken);
            // Do not expose invitation tokens, delivery errors, provider IDs, or unrelated finance data.
            return Results.Ok(new
            {
                items = page.Items.Select(item => new
                {
                    item.Id, item.QueueNumber, item.Name, item.Email, item.Reason, item.Status,
                    item.RequestedAt, item.ReviewedAt, item.ExpiresAt, item.DeliveryStatus
                }),
                page.NextAfter
            });
        }
        catch (ArgumentException)
        {
            return Results.Problem(title: "Invalid queue filter or page size.", statusCode: 400);
        }
    }

    private static async Task<IResult> ReviewAsync(HttpContext context, IMvpAccessService service,
        IOptions<RegistrationOptions> registration, Guid id, string action, CancellationToken cancellationToken)
    {
        ProtectResponse(context);
        if (!IsSameOrigin(context)) return Results.StatusCode(403);
        if (registration.Value.Mode != "RequestOnly")
            return Results.Problem(title: "Review requires invitation-only registration.", statusCode: 409);
        if (action is not ("approve" or "reject" or "resend"))
            return Results.Problem(title: "Invalid review action.", statusCode: 400);

        try
        {
            // The authenticated, configured owner ID is the reviewer; never accept it from the client.
            var owner = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            await service.ReviewAsync(id, action, $"owner:{owner}", cancellationToken);
            return Results.NoContent();
        }
        catch (InvalidOperationException)
        {
            // Approval may already be saved when email delivery fails. Never expose provider details.
            return Results.Problem(title: "Review not confirmed. Refresh the queue and check the delivery status before retrying.",
                statusCode: 409);
        }
    }

    private static IResult Asset(HttpContext context, string file, string contentType)
    {
        ProtectResponse(context);
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        var stream = typeof(AccessReviewEndpoints).Assembly.GetManifestResourceStream("AccessReview." + file)
            ?? throw new InvalidOperationException("Access review asset is missing.");
        return Results.Stream(stream, contentType);
    }

    // CORS only limits browser reading; reject cross-origin writes and reads
    // even when another middleware or proxy approves a preflight.
    private static bool IsSameOrigin(HttpContext context)
    {
        var origin = context.Request.Headers.Origin;
        return origin.Count == 0 || (origin.Count == 1 && string.Equals(origin.ToString(),
            context.Request.Scheme + "://" + context.Request.Host.ToUriComponent(),
            StringComparison.OrdinalIgnoreCase));
    }

    private static void ProtectResponse(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }
}
