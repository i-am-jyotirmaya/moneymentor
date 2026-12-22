using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using MoneyMentor.Api.Production;
using MoneyMentor.Application.Registration;

namespace MoneyMentor.Api.Endpoints.Public;

internal static class LandingWaitlistEndpoints
{
    private const int MaxBodyBytes = 4096;
    private const string LandingReason = "Landing waitlist (access contact requested; notice v1)";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static void MapLandingWaitlistEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/public/waitlist", SubmitAsync)
            .AllowAnonymous()
            .RequireCors(LandingWaitlistOptions.CorsPolicy)
            // Share the access-request budget: alternating entry points cannot evade it.
            .RequireRateLimiting(RateLimitPolicyNames.AccessRequest)
            .WithTags("Public")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status415UnsupportedMediaType)
            .Produces(StatusCodes.Status429TooManyRequests);

        // Explicit OPTIONS route for preflight with endpoint-specific CORS.
        endpoints.MapMethods("/api/public/waitlist", ["OPTIONS"], () => Results.NoContent())
            .AllowAnonymous()
            .RequireCors(LandingWaitlistOptions.CorsPolicy)
            .ExcludeFromDescription();
    }

    private static async Task<IResult> SubmitAsync(
        HttpContext context, LandingWaitlistOptions options,
        IOptions<RegistrationOptions> registration, IMvpAccessService service,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        // This is not an alternate registration path, even if registration becomes open.
        if (!options.Enabled || registration.Value.Mode != "RequestOnly")
            return Results.NotFound();

        // CORS alone is a browser read restriction, not a server-side write restriction.
        // Require a single exact Origin; it is not authentication and bots can spoof it.
        var origin = context.Request.Headers.Origin;
        if (origin.Count != 1 || !options.AllowedOrigins.Contains(origin.ToString(), StringComparer.Ordinal))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength > MaxBodyBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        // Bound reads even for chunked requests, and avoid logging malformed request bodies.
        var buffer = new byte[MaxBodyBytes + 1];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await context.Request.Body.ReadAsync(buffer.AsMemory(count), cancellationToken);
            if (read == 0) break;
            count += read;
        }
        if (count > MaxBodyBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        LandingWaitlistRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<LandingWaitlistRequest>(buffer.AsSpan(0, count), JsonOptions);
        }
        catch (JsonException)
        {
            return InvalidRequest();
        }

        // No free-text reason, password, identity, IP or tracking metadata from the landing page.
        if (request is null || !request.ContactRequested
            || string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Email)
            || request.Name.Any(char.IsControl) || request.Email.Any(char.IsControl))
            return InvalidRequest();

        var name = request.Name.Trim();
        var email = request.Email.Trim();
        if (name.Length > 128 || email.Length > 254 || email.Any(char.IsWhiteSpace)
            || !new EmailAddressAttribute().IsValid(email)
            || !MailAddress.TryCreate(email, out var address)
            || !string.Equals(address.Address, email, StringComparison.Ordinal)
            || !FitsNormalizedEmail(email))
            return InvalidRequest();

        await service.RequestAsync(name, email, LandingReason, cancellationToken);

        // Identical for newly queued, already requested, rejected, approved or registered emails.
        return Results.Accepted(value: new
        {
            Message = "Your request has been received. We’ll email you if access is approved."
        });
    }

    private static bool FitsNormalizedEmail(string email)
    {
        try
        {
            return email.Normalize().ToUpperInvariant().Length <= 256;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static IResult InvalidRequest() =>
        Results.Problem(title: "Enter a valid name and email and agree to access-related contact.",
            statusCode: StatusCodes.Status400BadRequest);

    private sealed class LandingWaitlistRequest
    {
        public LandingWaitlistRequest() { }
        public string? Name { get; init; }
        public string? Email { get; init; }
        public bool ContactRequested { get; init; }
    }
}
