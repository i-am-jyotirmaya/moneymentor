using System.Text.Json.Serialization;
using MoneyMentor.Application.Finance;

namespace MoneyMentor.Application.Assistant;

public interface IVoiceTranscriber
{
    Task<string> TranscribeAsync(Stream audio, string fileName, string contentType, string? language, CancellationToken ct);
}

public interface IVoiceTranscriptionSessionIssuer
{
    Task<VoiceTranscriptionSession> CreateAsync(CancellationToken ct);
}

public sealed record VoiceTranscriptionSession(string Token, string Version);

public interface IVoiceActionParser
{
    Task<VoiceActions> ParseAsync(string text, DateOnly today, string currency, CancellationToken ct);
}

public sealed record VoiceActions([property: JsonPropertyName("actions")] IReadOnlyList<VoiceAction> Actions);
public sealed record VoiceAction(string Action, VoiceActionData Data);
public sealed record VoiceActionData(string? Type = null, decimal? Amount = null, string? Description = null,
    string? Account = null, string? Merchant = null, string? Date = null, string? Currency = null,
    string? CounterpartyAccount = null, string? Question = null, string? Name = null, int? DurationMonths = null,
    FinanceQueryPlan? Query = null,
    [property: JsonPropertyName("payment_method")] string? PaymentMethod = null);

// Provider details and response bodies must not leak into API errors.
public sealed class VoiceProviderException(string message, bool unavailable = false) : Exception(message)
{
    public bool Unavailable { get; } = unavailable;
}
