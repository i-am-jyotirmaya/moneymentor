using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MoneyMentor.Infrastructure.Goals;
using MoneyMentor.Infrastructure.JudgementReports;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

public sealed class MemoryEmbeddingBatchTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 2)]
    public async Task DuplicateOrOutOfRangeBatchIndexIsRejected(int first, int second)
    {
        var values = new float[MemoryEmbeddingClient.Dimensions];
        values[0] = 1;
        var json = JsonSerializer.Serialize(new
        {
            data = new[] { new { index = first, embedding = values }, new { index = second, embedding = values } }
        });
        using var http = new HttpClient(new Handler(json)) { BaseAddress = new Uri("https://api.openai.com/v1/") };
        var client = new MemoryEmbeddingClient(http, Options.Create(new OpenAiGoalPlanningOptions { ApiKey = "test-key" }));
        await Assert.ThrowsAsync<JsonException>(() => client.EmbedBatchAsync(["expense one", "expense two"],
            TestContext.Current.CancellationToken));
    }

    private sealed class Handler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}
