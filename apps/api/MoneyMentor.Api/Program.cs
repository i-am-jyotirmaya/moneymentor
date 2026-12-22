using MoneyMentor.Api.Logging;
using MoneyMentor.Infrastructure.Logging;
using System.Globalization;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using MoneyMentor.Infrastructure.Jev;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Application.Dashboard;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.Goals;
using MoneyMentor.Application.InputParsing;
using MoneyMentor.Application.Telemetry;
using MoneyMentor.Api.Endpoints;
using MoneyMentor.Api.Endpoints.Auth;
using MoneyMentor.Api.Endpoints.AccessReview;
using MoneyMentor.Api.Endpoints.Privacy;
using MoneyMentor.Api.Endpoints.Public;
using MoneyMentor.Api.Production;
using MoneyMentor.Infrastructure;

var platformPort = Environment.GetEnvironmentVariable("PORT");
if (int.TryParse(platformPort, out var parsedPort) && parsedPort is > 0 and <= 65535)
{
    Environment.SetEnvironmentVariable("ASPNETCORE_HTTP_PORTS", parsedPort.ToString(CultureInfo.InvariantCulture));
}

var builder = WebApplication.CreateBuilder(args);
if (builder.Environment.IsDevelopment())
{
    var localProviderPath = Path.Combine(builder.Environment.ContentRootPath, ".env.local");
    if (File.Exists(localProviderPath))
    {
        using var localProviderFile = File.OpenRead(localProviderPath);
        var localProviders = new ConfigurationBuilder().AddIniStream(localProviderFile).Build();
        string[] localProviderKeys =
        [
            "CARTESIA_API_KEY", "CARTESIA_MODEL", "CARTESIA_LANGUAGE",
            "OPENROUTER_API_KEY", "OPENROUTER_PRESET", "JEV_API_KEY"
        ];

        foreach (var key in localProviderKeys)
        {
            if (builder.Configuration[key] is null && localProviders[key] is { Length: > 0 } value)
            {
                builder.Configuration[key] = value;
            }
        }
    }
}
builder.Logging.AddCloudWatchConsole();
const string WebCorsPolicy = "MoneyMentorWeb";
var allowedOrigins = ResolveAllowedOrigins(builder.Configuration);
var allowLocalhostCors = builder.Configuration.GetValue<bool>("Cors:AllowLocalhost")
    || builder.Configuration.GetValue<bool>("CORS_ALLOW_LOCALHOST");
if (builder.Environment.IsDevelopment() && allowedOrigins.Length == 0)
{
    allowedOrigins =
    [
        "http://localhost:3000",
        "http://localhost:3001",
        "http://127.0.0.1:3000",
        "http://127.0.0.1:3001"
    ];
}

ValidateProductionConfiguration(builder, allowedOrigins, allowLocalhostCors);
var landingWaitlist = builder.Configuration.GetSection(LandingWaitlistOptions.SectionName)
    .Get<LandingWaitlistOptions>() ?? new LandingWaitlistOptions();
landingWaitlist.Validate(builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing"));
builder.Services.AddSingleton(landingWaitlist);
var accessReview = builder.Configuration.GetSection(AccessReviewOptions.Section).Get<AccessReviewOptions>()
    ?? new AccessReviewOptions();
accessReview.Validate();
builder.Services.AddSingleton(accessReview);

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddScoped<MonthlyDashboardBuilder>();
builder.Services.AddScoped<IMonthlyDashboardService, MonthlyDashboardService>();
builder.Services.AddScoped<FinanceQuestionParser>();
builder.Services.AddSingleton<IFinanceQueryContextStore, InMemoryFinanceQueryContextStore>();
builder.Services.AddScoped<IFinanceQuestionService, FinanceQuestionService>();
builder.Services.AddScoped<IFinanceInputClassifier, HeuristicFinanceInputClassifier>();
builder.Services.AddScoped<IAssistantMessageService, AssistantMessageService>();
builder.Services.AddSingleton<MoneyMentor.Application.Transactions.FinancialEventDraftStore>();
builder.Services.AddScoped<MoneyMentor.Application.Transactions.FinancialEventInputProcessor>();
builder.Services.AddSingleton<IGoalInputDraftStore, InMemoryGoalInputDraftStore>();
builder.Services.AddScoped<IExpenseInputParser, HeuristicExpenseInputParser>();
builder.Services.AddSingleton<IExpenseInputDraftStore, InMemoryExpenseInputDraftStore>();
builder.Services.AddScoped<IExpenseInputProcessor, ExpenseInputProcessor>();
builder.Services.AddScoped<IIncomeInputParser, HeuristicIncomeInputParser>();
builder.Services.AddSingleton<IIncomeInputDraftStore, InMemoryIncomeInputDraftStore>();
builder.Services.AddScoped<IIncomeInputProcessor, IncomeInputProcessor>();
builder.Services.AddMoneyMentorAuth(builder.Configuration);
builder.Services.AddAuthorization(options => options.AddPolicy(
    AccessReviewOptions.OwnerPolicy, policy => policy.RequireAuthenticatedUser()
        .RequireAssertion(context => accessReview.IsOwner(context.User))));
builder.Services.Configure<ProductOptions>(builder.Configuration.GetSection(ProductOptions.SectionName));
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["traceId"] =
            Activity.Current?.Id ?? context.HttpContext.TraceIdentifier);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var value in builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
    {
        if (IPAddress.TryParse(value, out var address))
        {
            options.KnownProxies.Add(address);
        }
    }
});
builder.Services.AddCors(options =>
{
    options.AddPolicy(
        WebCorsPolicy,
        policy => policy
            .WithOrigins(allowedOrigins)
            .WithHeaders("Authorization", "Content-Type")
            .WithMethods("GET", "POST", "PATCH", "DELETE", "OPTIONS")
            .WithExposedHeaders("Retry-After", "Content-Disposition", "X-Request-ID")
            .AllowCredentials());
    options.AddPolicy(LandingWaitlistOptions.CorsPolicy, policy => policy
        .WithOrigins(landingWaitlist.Enabled ? landingWaitlist.AllowedOrigins : [])
        .WithHeaders("Content-Type")
        .WithMethods("POST")
        .WithExposedHeaders("Retry-After"));
});
var rateLimits = builder.Configuration.GetSection(RateLimitSettings.SectionName).Get<RateLimitSettings>()
    ?? new RateLimitSettings();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        MoneyMentorTelemetry.RateLimitRejections.Add(1);
        if (context.HttpContext.Request.Path.StartsWithSegments("/api/public/waitlist"))
            context.HttpContext.Response.Headers.CacheControl = "no-store";
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        await Results.Problem(
            title: "Too many requests.",
            detail: "Please wait before trying again.",
            statusCode: StatusCodes.Status429TooManyRequests)
            .ExecuteAsync(context.HttpContext);
    };
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        CreateFixedWindowPartition(
            GetRequestPartition(context),
            context.User.Identity?.IsAuthenticated == true
                ? rateLimits.AuthenticatedPerMinute
                : rateLimits.AnonymousPerMinute,
            TimeSpan.FromMinutes(1)));
    options.AddPolicy(RateLimitPolicyNames.Signup, context =>
        CreateFixedWindowPartition(GetClientPartition(context), rateLimits.SignupsPerHour, TimeSpan.FromHours(1)));
    options.AddPolicy(RateLimitPolicyNames.AccessRequest, context =>
        CreateFixedWindowPartition(GetClientPartition(context), rateLimits.AccessRequestsPerHour, TimeSpan.FromHours(1)));
    options.AddPolicy(RateLimitPolicyNames.Login, context =>
        CreateFixedWindowPartition(GetClientPartition(context), rateLimits.LoginsPerFiveMinutes, TimeSpan.FromMinutes(5)));
    options.AddPolicy(RateLimitPolicyNames.Session, context =>
        CreateFixedWindowPartition(GetSessionPartition(context), rateLimits.SessionsPerFiveMinutes, TimeSpan.FromMinutes(5)));
    options.AddPolicy(RateLimitPolicyNames.Invitation, context =>
        CreateFixedWindowPartition(GetRequestPartition(context), rateLimits.InvitationsPerHour, TimeSpan.FromHours(1)));
    options.AddPolicy(RateLimitPolicyNames.Privacy, context =>
        CreateFixedWindowPartition(GetRequestPartition(context), rateLimits.PrivacyOperationsPerHour, TimeSpan.FromHours(1)));
});
builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
var metricsEndpoint = builder.Configuration["Metrics:OtlpEndpoint"] ?? otlpEndpoint;
// Register the observable gauge even when no request or background job has used the meter yet.
_ = MoneyMentorTelemetry.TelemetryHeartbeat;
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(
        serviceName: "Spndrr.Api",
        serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString())
        .AddAttributes(new Dictionary<string, object>
        {
            ["deployment.environment.name"] = builder.Environment.EnvironmentName
        }))
    .WithTracing(tracing =>
    {
        tracing
            .AddSource(MoneyMentorTelemetry.SourceName)
            .AddAspNetCoreInstrumentation(options =>
                options.Filter = context => !context.Request.Path.StartsWithSegments("/health"))
            .AddHttpClientInstrumentation();
        if (Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var endpoint))
        {
            tracing.AddOtlpExporter(options => options.Endpoint = endpoint);
        }
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter(MoneyMentorTelemetry.SourceName)
            .AddAspNetCoreInstrumentation();
        if (!builder.Configuration.GetValue<bool>("Metrics:CoreOnly"))
        {
            metrics.AddHttpClientInstrumentation().AddRuntimeInstrumentation();
        }
        if (Uri.TryCreate(metricsEndpoint, UriKind.Absolute, out var endpoint))
        {
            metrics.AddOtlpExporter(options => options.Endpoint = endpoint);
        }
    });
builder.Logging.AddOpenTelemetry(options =>
{
    options.IncludeFormattedMessage = true;
    options.IncludeScopes = true;
    if (Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var endpoint))
    {
        options.AddOtlpExporter(exporter => exporter.Endpoint = endpoint);
    }
});

var app = builder.Build();
var jevOptions = app.Services.GetRequiredService<IOptions<JevOptions>>().Value;
app.Logger.LogInformation("Jev configuration loaded. JevConfigured={JevConfigured} TimeoutSeconds={JevTimeoutSeconds}",
    !string.IsNullOrWhiteSpace(jevOptions.ApiKey), Math.Clamp(jevOptions.TimeoutSeconds, 1, 30));

app.UseMiddleware<RequestLoggingMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseExceptionHandler();
}

app.UseStatusCodePages(async statusCodeContext =>
{
    var response = statusCodeContext.HttpContext.Response;
    await Results.Problem(
        title: ReasonPhrases.GetReasonPhrase(response.StatusCode),
        statusCode: response.StatusCode)
        .ExecuteAsync(statusCodeContext.HttpContext);
});

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors(WebCorsPolicy);
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<PrivacyConsentMiddleware>();
app.UseAuthorization();
app.MapMoneyMentorEndpoints();
app.MapLandingWaitlistEndpoints();
if (accessReview.Enabled)
    app.MapAccessReviewEndpoints();
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("ready")
});

app.Run();

static RateLimitPartition<string> CreateFixedWindowPartition(
    string key,
    int permitLimit,
    TimeSpan window) =>
    RateLimitPartition.GetFixedWindowLimiter(
        key,
        _ => new FixedWindowRateLimiterOptions
        {
            AutoReplenishment = true,
            PermitLimit = permitLimit,
            QueueLimit = 0,
            Window = window
        });

static string GetRequestPartition(HttpContext context) =>
    context.User.FindFirstValue(ClaimTypes.NameIdentifier)
    ?? GetClientPartition(context);

static string GetSessionPartition(HttpContext context) =>
    context.User.FindFirstValue("sid")
    ?? HashRefreshCookie(context)
    ?? GetClientPartition(context);

static string? HashRefreshCookie(HttpContext context)
{
    if (context.Request.Cookies.TryGetValue(AuthCookieOptions.SessionCookieName, out var sessionId)
        && Guid.TryParse(sessionId, out var parsedSessionId))
    {
        return parsedSessionId.ToString("N");
    }

    if (!context.Request.Cookies.TryGetValue(
            AuthCookieOptions.RefreshCookieName,
            out var refreshToken)
        || string.IsNullOrWhiteSpace(refreshToken))
    {
        return null;
    }

    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));
}

static string GetClientPartition(HttpContext context) =>
    context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

static string[] ResolveAllowedOrigins(IConfiguration configuration)
{
    var indexedOrigins = configuration
        .GetSection("Cors:AllowedOrigins")
        .Get<string[]>() ?? [];
    var environmentOrigins = new[]
        {
            configuration["CORS_ALLOWED_ORIGINS"],
            configuration["CORS_ORIGIN"]
        }
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .SelectMany(value => value!.Split(
            [',', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    return indexedOrigins
        .Concat(environmentOrigins)
        .Where(origin => !string.IsNullOrWhiteSpace(origin))
        .Select(origin => origin.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

static void ValidateProductionConfiguration(
    WebApplicationBuilder builder,
    IReadOnlyCollection<string> allowedOrigins,
    bool allowLocalhostCors)
{
    if (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing"))
    {
        return;
    }

    if (allowedOrigins.Count == 0
        || allowedOrigins.Any(origin =>
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || origin.Contains('*', StringComparison.Ordinal)
            || (uri.IsLoopback
                ? !allowLocalhostCors
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                : uri.Scheme != Uri.UriSchemeHttps)))
    {
        throw new InvalidOperationException(
            "Production CORS origins must be explicit HTTPS origins. "
            + "Loopback origins require CORS_ALLOW_LOCALHOST=true.");
    }

    if (string.IsNullOrWhiteSpace(builder.Configuration["Product:SupportEmail"])
        || !Uri.TryCreate(builder.Configuration["Product:PublicWebUrl"], UriKind.Absolute, out var publicWebUri)
        || publicWebUri.Scheme != Uri.UriSchemeHttps)
    {
        throw new InvalidOperationException("Production public URL and support email are required.");
    }

    var signingKey = builder.Configuration["Jwt:SigningKey"];
    if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
    {
        throw new InvalidOperationException("The production JWT signing key must contain at least 32 bytes.");
    }

    if (!builder.Configuration.GetValue("AuthCookie:Secure", true))
    {
        throw new InvalidOperationException("Production auth cookies must be secure.");
    }

    var allowedHosts = builder.Configuration["AllowedHosts"];
    if (string.IsNullOrWhiteSpace(allowedHosts) || allowedHosts == "*")
    {
        throw new InvalidOperationException("Production AllowedHosts must be explicit.");
    }
}

public partial class Program;
