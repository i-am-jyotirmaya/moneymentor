using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MoneyMentor.Infrastructure;
using MoneyMentor.Infrastructure.JudgementReports;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

public sealed class EmbeddingProviderTests
{
    [Theory]
    [InlineData("OpenAI", false, "openai-key")]
    [InlineData("OpenRouterTrial", true, "router-key")]
    [InlineData("OpenRouterTrial", true, "")]
    public void ProviderSelectionUsesOnlyTheSelectedKey(string provider, bool syntheticDataOnly, string expectedKey)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:MoneyMentorDb"] = "Host=localhost;Database=unused",
            ["Embeddings:Provider"] = provider,
            ["Embeddings:SyntheticDataOnly"] = syntheticDataOnly.ToString(),
            ["OPENAI_API_KEY"] = "openai-key",
            ["OPENROUTER_API_KEY"] = expectedKey == "" ? "" : "router-key"
        }).Build();
        using var services = new ServiceCollection().AddInfrastructure(config).BuildServiceProvider();
        var options = services.GetRequiredService<IOptions<MemoryEmbeddingOptions>>().Value;
        Assert.Equal(expectedKey, options.ApiKey);
    }

    [Fact]
    public void TrialRequiresSyntheticDataConfiguration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:MoneyMentorDb"] = "Host=localhost;Database=unused",
            ["Embeddings:Provider"] = "OpenRouterTrial"
        }).Build();
        using var services = new ServiceCollection().AddInfrastructure(config).BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() =>
            services.GetRequiredService<IOptions<MemoryEmbeddingOptions>>().Value);
    }

    [Theory]
    [InlineData("search_query")]
    [InlineData("search_document")]
    public async Task TrialSendsCorrectInputTypeAndUsesExistingIndexWidth(string inputType)
    {
        using var handler = new EmbeddingHandler(request =>
        {
            Assert.Equal("https://openrouter.ai/api/v1/embeddings", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer trial-key", request.Headers.Authorization!.ToString());
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://openrouter.ai/api/v1/") };
        var client = new MemoryEmbeddingClient(http, Options.Create(new MemoryEmbeddingOptions
        {
            Provider = MemoryEmbeddingProvider.OpenRouterTrial,
            SyntheticDataOnly = true,
            ApiKey = "trial-key"
        }));

        var purpose = inputType == "search_query" ? EmbeddingInputType.Query : EmbeddingInputType.Document;
        var vector = await client.EmbedAsync("synthetic text", purpose, TestContext.Current.CancellationToken);

        Assert.NotNull(vector);
        Assert.Equal(1536, vector.Length);
        Assert.Equal(1f, vector[0]);
        var payload = handler.Payload;
        Assert.Equal("nvidia/nemotron-3.5-embed-8b:free", payload.GetProperty("model").GetString());
        Assert.Equal("synthetic text", payload.GetProperty("input").GetString());
        Assert.Equal(inputType, payload.GetProperty("input_type").GetString());
        Assert.Equal(1536, payload.GetProperty("dimensions").GetInt32());
        Assert.Equal("float", payload.GetProperty("encoding_format").GetString());
    }

    private sealed class EmbeddingHandler(Action<HttpRequestMessage> verify) : HttpMessageHandler
    {
        public JsonElement Payload { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            verify(request);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Payload = document.RootElement.Clone();
            var embedding = new float[4096];
            embedding[0] = 1;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { data = new[] { new { index = 0, embedding } } })
            };
        }
    }
}
