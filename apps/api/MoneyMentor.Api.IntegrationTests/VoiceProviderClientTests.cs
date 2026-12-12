using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Infrastructure.Assistant;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

public sealed class VoiceProviderClientTests
{
    [Fact]
    public async Task Cartesia_sends_multipart_audio_and_returns_transcript()
    {
        var handler = new Handler("""{"text":"milk 35"}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.cartesia.ai/") };
        var provider = new CartesiaVoiceTranscriber(client, Options.Create(new VoiceProviderOptions { CartesiaApiKey = "test-key" }));
        var text = await provider.TranscribeAsync(new MemoryStream([1, 2, 3]), "clip.wav", "audio/wav", "hi", TestContext.Current.CancellationToken);
        Assert.Equal("milk 35", text);
        Assert.Equal("/stt", handler.Path);
        Assert.Equal("Bearer test-key", handler.Authorization);
        Assert.Contains("ink-whisper", handler.Body);
        Assert.Contains("clip.wav", handler.Body);
        Assert.Contains("hi", handler.Body);
    }

    [Fact]
    public async Task OpenRouter_uses_the_preset_and_parses_actions()
    {
        var payload = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content = """{"actions":[{"action":"LOG_TRANSACTION","data":{"type":"expense","amount":35,"description":"milk","account":"Kotak UPI","payment_method":"BHIM"}}]}""" } } } });
        var handler = new Handler(payload);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://openrouter.ai/api/v1/") };
        var provider = new OpenRouterVoiceActionParser(client, Options.Create(new VoiceProviderOptions { OpenRouterApiKey = "test-key", OpenRouterPreset = "spndrr" }));
        var result = await provider.ParseAsync("milk 35", new(2026, 11, 30), "INR", TestContext.Current.CancellationToken);
        var action = Assert.Single(result.Actions);
        Assert.Equal("Kotak UPI", action.Data.Account);
        Assert.Equal("BHIM", action.Data.PaymentMethod);
        Assert.Equal("/api/v1/chat/completions", handler.Path);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal("@preset/spndrr", request.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task OpenRouter_parses_structured_finance_queries()
    {
        const string question = "How much did I spend on groceries this month?";
        const string content = """
            {"actions":[{"action":"QUERY_TRANSACTIONS","data":{
                "question":"How much did I spend on groceries this month?",
                "query":{"operation":"spending_total","periodStart":"2026-11-01","periodEnd":"2026-11-30","category":"groceries"}
            }}]}
            """;
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { content } } }
        });
        using var client = new HttpClient(new Handler(payload)) { BaseAddress = new Uri("https://openrouter.ai/api/v1/") };
        var provider = new OpenRouterVoiceActionParser(client, Options.Create(new VoiceProviderOptions
        {
            OpenRouterApiKey = "test-key", OpenRouterPreset = "spndrr"
        }));

        var result = await provider.ParseAsync(question, new(2026, 11, 30), "INR", TestContext.Current.CancellationToken);

        var action = Assert.Single(result.Actions);
        Assert.Equal("QUERY_TRANSACTIONS", action.Action);
        Assert.Equal(question, action.Data.Question);
        Assert.Null(action.Data.PaymentMethod);
        Assert.NotNull(action.Data.Query);
        Assert.Equal("spending_total", action.Data.Query.Operation);
        Assert.Equal("2026-11-01", action.Data.Query.PeriodStart);
        Assert.Equal("2026-11-30", action.Data.Query.PeriodEnd);
        Assert.Equal("groceries", action.Data.Query.Category);
    }

    [Fact]
    public async Task Malformed_output_is_rejected()
    {
        var handler = new Handler("""{"choices":[{"message":{"content":"not JSON"}}]}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://openrouter.ai/api/v1/") };
        var provider = new OpenRouterVoiceActionParser(client, Options.Create(new VoiceProviderOptions { OpenRouterApiKey = "test-key", OpenRouterPreset = "spndrr" }));
        await Assert.ThrowsAsync<VoiceProviderException>(() => provider.ParseAsync("milk 35", new(2026, 11, 30), "INR", TestContext.Current.CancellationToken));
    }

    private sealed class Handler(string response) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? Path { get; private set; }
        public string? Authorization { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri?.AbsolutePath;
            Authorization = request.Headers.Authorization?.ToString();
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }
}
