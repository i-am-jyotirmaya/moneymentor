using MoneyMentor.Api.Endpoints;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Households;
using MoneyMentor.Domain.Enums;

namespace MoneyMentor.Api.Endpoints.Assistant;

public static class AssistantEndpoints
{
    public static RouteGroupBuilder MapAssistantEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints
            .MapGroup("/api/assistant")
            .RequireAuthorization()
            .WithTags("Assistant");

        group.MapPost("/history/sync", SyncHistoryAsync)
            .WithName("SyncChatHistory")
            .Produces<ChatHistoryPage>()
            .ProducesValidationProblem();

        group.MapPost("/messages", SubmitMessageAsync)
            .WithName("SubmitAssistantMessage")
            .Produces<AssistantMessageResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesValidationProblem();

        group.MapPost("/transcribe", TranscribeAsync)
            .WithName("TranscribeAssistantAudio")
            .DisableAntiforgery(); // Authenticated bearer-token API, not a cookie-authenticated form.

        group.MapPost("/transcription-session", CreateTranscriptionSessionAsync)
            .WithName("CreateAssistantTranscriptionSession");

        return group;
    }

    private static async Task<IResult> SyncHistoryAsync(ChatSyncRequest request, HttpContext context,
        IAppUserProfileService users, IChatHistoryService history, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var identity = AppUserIdentityFactory.FromPrincipal(context.User);
        if (identity is null) return Results.Unauthorized();
        if (request.HouseholdId == Guid.Empty || request.Messages is null || request.Messages.Count > 40
            || request.Messages.Any(m => m is null || m.Id == Guid.Empty || m.Role is not ("user" or "assistant")
                || m.Text is null || m.Text.Length > (m.Role == "user" ? 4000 : 8000) || m.Text.Contains('\0')
                || m.SentAt is < 0 or > 253402300799999
                || (m.Role == "user" && (m.TransactionId != null || m.ContextId != null || m.Undone)))
            || request.Messages.Select(m => m.Id).Distinct().Count() != request.Messages.Count)
            return EndpointValidation.ValidationProblem("messages", "Supply up to 40 valid, distinct chat messages.");
        try
        {
            var user = context.Features.Get<AppUserContext>() ?? await users.ResolveAsync(identity, ct);
            return Results.Ok(await history.SyncAsync(user, request, ct));
        }
        catch (HouseholdNotFoundException) { return Results.NotFound(); }
        catch (ChatMessageConflictException) { return Results.Conflict(); }
    }

    private static async Task<IResult> CreateTranscriptionSessionAsync(IVoiceTranscriptionSessionIssuer issuer,
        HttpContext context, CancellationToken ct)
    {
        if (AppUserIdentityFactory.FromPrincipal(context.User) is null) return Results.Unauthorized();

        context.Response.Headers.CacheControl = "no-store";
        try { return Results.Ok(await issuer.CreateAsync(ct)); }
        catch (VoiceProviderException exception) { return ProviderProblem(exception); }
    }

    private static async Task<IResult> TranscribeAsync(IFormFile audio, string? language,
        IVoiceTranscriber transcriber, HttpContext context, CancellationToken ct)
    {
        if (AppUserIdentityFactory.FromPrincipal(context.User) is null) return Results.Unauthorized();
        if (audio.Length is <= 0 or > 5 * 1024 * 1024)
            return EndpointValidation.ValidationProblem("audio", "Upload an audio recording of up to 5 MB.");
        var (extension, mediaType) = audio.ContentType.Split(';')[0].ToLowerInvariant() switch
        {
            "audio/webm" => ("webm", "audio/webm"),
            "audio/ogg" => ("ogg", "audio/ogg"),
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => ("m4a", "audio/mp4"),
            "audio/wav" or "audio/x-wav" => ("wav", "audio/wav"),
            "audio/mpeg" => ("mp3", "audio/mpeg"),
            _ => ("", "")
        };
        if (extension.Length == 0) return EndpointValidation.ValidationProblem("audio", "Unsupported audio format.");
        if (language is not null && language is not ("en" or "hi" or "es" or "fr" or "ja" or "de" or "pt"))
            return EndpointValidation.ValidationProblem("language", "Unsupported transcription language.");
        try
        {
            await using var stream = audio.OpenReadStream();
            var text = await transcriber.TranscribeAsync(stream, $"recording.{extension}", mediaType, language, ct);
            return Results.Ok(new { text });
        }
        catch (VoiceProviderException exception) { return ProviderProblem(exception); }
    }

    private static IResult ProviderProblem(VoiceProviderException exception) => Results.Problem(
        title: "Voice processing failed.", detail: exception.Message,
        statusCode: exception.Unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway);

    private static async Task<IResult> SubmitMessageAsync(
        AssistantMessageRequest request,
        HttpContext httpContext,
        IAssistantMessageService assistantMessageService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger(typeof(AssistantEndpoints));
        logger.LogInformation("Assistant message received.");
        var validationResult = EndpointValidation.Validate(request);
        if (validationResult is not null)
        {
            return validationResult;
        }

        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return EndpointValidation.ValidationProblem(
                nameof(request.Text),
                "Assistant message text is required.");
        }

        if (request.HouseholdId == Guid.Empty)
        {
            return EndpointValidation.ValidationProblem(
                nameof(request.HouseholdId),
                "HouseholdId must be a non-empty GUID when provided.");
        }

        if (!Enum.TryParse<InputMode>(request.InputMode, ignoreCase: true, out var inputMode))
        {
            return EndpointValidation.ValidationProblem(
                nameof(request.InputMode),
                "InputMode must be Text, Voice, or System.");
        }

        var identity = AppUserIdentityFactory.FromPrincipal(httpContext.User);
        if (identity is null)
        {
            return Results.Unauthorized();
        }

        AssistantMessageResult result;
        try
        {
            result = await assistantMessageService.ProcessAsync(
                new AssistantMessageCommand(
                    request.Text.Trim(),
                    identity.AuthProvider,
                    identity.AuthSubject,
                    request.HouseholdId,
                    inputMode,
                    request.TransactionDate,
                    request.CurrencyCode,
                    request.Locale,
                    identity.Email,
                    identity.DisplayName,
                    request.FinanceContextId),
                cancellationToken);
        }
        catch (HouseholdNotFoundException)
        {
            logger.LogInformation("Assistant message rejected. Reason={AssistantRejectionReason}", "household_unavailable");
            return Results.NotFound();
        }
        catch (VoiceProviderException exception) { return ProviderProblem(exception); }
        catch (MoneyMentor.Application.Goals.GoalValidationException exception)
        { return EndpointValidation.ValidationProblem("goal", exception.Message); }
        catch (MoneyMentor.Application.Transactions.FinancialTransactionValidationException exception)
        {
            logger.LogInformation("Assistant message rejected. Reason={AssistantRejectionReason}", "financial_validation");
            return EndpointValidation.ValidationProblem("financialEvent", exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            logger.LogInformation("Assistant message rejected. Reason={AssistantRejectionReason}", "operation_forbidden");
            return Results.Problem(
                title: "Assistant message could not be processed.",
                detail: exception.Message,
                statusCode: StatusCodes.Status403Forbidden);
        }

        logger.LogInformation("Assistant message completed. Intent={AssistantIntent} Status={AssistantStatus} TransactionCreated={TransactionCreated}",
            result.Intent, result.Status, result.Transaction is not null);
        return Results.Ok(new AssistantMessageResponse(
            result.Status,
            result.Intent,
            result.AssistantMessage,
            result.Transaction,
            result.ParsedDebug,
            result.FinanceAnswer,
            result.Errors)
        {
            ParsedIncomeDebug = result.ParsedIncomeDebug,
            Transactions = result.Transactions,
            Goal = result.Goal
        });
    }
}
