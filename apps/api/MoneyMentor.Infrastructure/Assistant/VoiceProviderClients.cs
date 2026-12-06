using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Application.Telemetry;

namespace MoneyMentor.Infrastructure.Assistant;

public sealed class VoiceProviderOptions
{
    public string? CartesiaApiKey { get; set; }
    public string CartesiaVersion { get; set; } = "2026-03-01";
    public string CartesiaStreamingVersion { get; set; } = "2026-08-14";
    public string CartesiaModel { get; set; } = "ink-whisper";
    public string CartesiaLanguage { get; set; } = "en";
    public string? OpenRouterApiKey { get; set; }
    public string? OpenRouterPreset { get; set; }
}

public sealed class CartesiaVoiceTranscriber(HttpClient http, IOptions<VoiceProviderOptions> options) : IVoiceTranscriber
{
    public async Task<string> TranscribeAsync(Stream audio, string fileName, string contentType, string? language, CancellationToken ct)
    {
        var config = options.Value;
        if (string.IsNullOrWhiteSpace(config.CartesiaApiKey)) throw new VoiceProviderException("Voice transcription is not configured.", true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "stt");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.CartesiaApiKey);
        request.Headers.Add("Cartesia-Version", config.CartesiaVersion);
        using var form = new MultipartFormDataContent();
        using var file = new StreamContent(audio);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(file, "file", fileName);
        form.Add(new StringContent(config.CartesiaModel), "model");
        form.Add(new StringContent(language ?? config.CartesiaLanguage), "language");
        request.Content = form;
        using var body = await VoiceProviderHttp.SendAsync(http, request, "cartesia", "transcription", ct);
        if (!body.RootElement.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            throw new VoiceProviderException("The transcription provider returned an invalid response.");
        var transcript = text.GetString()!.Trim();
        if (transcript.Length is 0 or > 4000) throw new VoiceProviderException("No usable speech was captured. Please try again.");
        return transcript;
    }
}

public sealed class CartesiaTranscriptionSessionIssuer(HttpClient http, IOptions<VoiceProviderOptions> options)
    : IVoiceTranscriptionSessionIssuer
{
    public async Task<VoiceTranscriptionSession> CreateAsync(CancellationToken ct)
    {
        var config = options.Value;
        if (string.IsNullOrWhiteSpace(config.CartesiaApiKey))
            throw new VoiceProviderException("Voice transcription is not configured.", true);

        using var request = new HttpRequestMessage(HttpMethod.Post, "access-token");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.CartesiaApiKey);
        request.Headers.Add("Cartesia-Version", config.CartesiaVersion);
        request.Content = JsonContent.Create(new { grants = new { stt = true }, expires_in = 60 });
        using var body = await VoiceProviderHttp.SendAsync(http, request, "cartesia", "transcription_session", ct);
        if (!body.RootElement.TryGetProperty("token", out var token)
            || token.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(token.GetString()))
            throw new VoiceProviderException("The transcription provider did not issue an access token.");

        return new VoiceTranscriptionSession(token.GetString()!, config.CartesiaStreamingVersion);
    }
}

public sealed class OpenRouterVoiceActionParser(HttpClient http, IOptions<VoiceProviderOptions> options) : IVoiceActionParser
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<VoiceActions> ParseAsync(string text, DateOnly today, string currency, CancellationToken ct)
    {
        var config = options.Value;
        if (string.IsNullOrWhiteSpace(config.OpenRouterApiKey) || string.IsNullOrWhiteSpace(config.OpenRouterPreset))
            throw new VoiceProviderException("Voice action parsing is not configured.", true);
        var preset = config.OpenRouterPreset.Trim();
        if (!preset.StartsWith("@preset/", StringComparison.Ordinal)) preset = "@preset/" + preset;
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.OpenRouterApiKey);
        request.Content = JsonContent.Create(new
        {
            model = preset,
            messages = new[] { new { role = "user", content = JsonSerializer.Serialize(new { text, today = today.ToString("yyyy-MM-dd"), currency }, Json) } },
            stream = false
        });
        using var body = await VoiceProviderHttp.SendAsync(http, request, "openrouter", "voice_parse", ct);
        try
        {
            var choice = body.RootElement.GetProperty("choices")[0];
            if (choice.TryGetProperty("finish_reason", out var finish) && finish.GetString() != "stop") throw new JsonException();
            var content = choice.GetProperty("message").GetProperty("content").GetString();
            var parsed = JsonSerializer.Deserialize<VoiceActions>(content ?? "", Json);
            if (parsed?.Actions is not { Count: > 0 and <= 10 } || parsed.Actions.Any(x => x is null || x.Data is null || string.IsNullOrWhiteSpace(x.Action)))
                throw new JsonException();
            return parsed;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        {
            throw new VoiceProviderException("The action parser returned invalid JSON. No actions were executed.");
        }
    }
}

internal static class VoiceProviderHttp
{
    public static async Task<JsonDocument> SendAsync(HttpClient http, HttpRequestMessage request, string provider, string operation, CancellationToken ct)
    {
        using var measurement = new ProviderCallMeasurement(provider, operation);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                measurement.HttpError(response.StatusCode);
                throw new VoiceProviderException("The voice provider is temporarily unavailable.");
            }
            var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            measurement.Succeeded();
            return body;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { measurement.TimedOut(); throw new VoiceProviderException("The voice provider timed out."); }
        catch (OperationCanceledException) { measurement.Cancelled(); throw; }
        catch (HttpRequestException) { measurement.NetworkError(); throw new VoiceProviderException("The voice provider is temporarily unavailable."); }
        catch (JsonException) { measurement.InvalidResponse(); throw new VoiceProviderException("The voice provider returned an invalid response."); }
    }
}
