using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MoneyMentor.Application.Telemetry;

namespace MoneyMentor.Infrastructure.JudgementReports;

internal enum MemoryEmbeddingProvider
{
    OpenAI,
    OpenRouterTrial
}

internal enum EmbeddingInputType
{
    Document,
    Query
}

internal sealed class MemoryEmbeddingOptions
{
    public const string SectionName = "Embeddings";

    public MemoryEmbeddingProvider Provider { get; set; } = MemoryEmbeddingProvider.OpenAI;
    public bool SyntheticDataOnly { get; set; }
    public string? ApiKey { get; set; }
    public bool IsOpenRouterTrial => Provider == MemoryEmbeddingProvider.OpenRouterTrial;
}

internal sealed class MemoryEmbeddingClient(HttpClient client, IOptions<MemoryEmbeddingOptions> options)
{
    public const int Dimensions = 1536;
    public const string OpenAiModel = "text-embedding-3-small";
    public const string OpenRouterModel = "nvidia/nemotron-3.5-embed-8b:free";
    private const int OpenRouterNativeDimensions = 4096;

    public string Model => options.Value.IsOpenRouterTrial ? OpenRouterModel : OpenAiModel;
    public bool IsEnabled => (!options.Value.IsOpenRouterTrial || options.Value.SyntheticDataOnly)
        && !string.IsNullOrWhiteSpace(options.Value.ApiKey);

    public async Task<float[]?> EmbedAsync(string text, EmbeddingInputType inputType,
        CancellationToken cancellationToken, string operation = "memory_embedding")
    {
        var result = await EmbedInputsAsync([text], text, inputType, operation, cancellationToken);
        return result?[0];
    }

    // Batch one owner/household at a time, using the returned index rather than assuming response order.
    public Task<float[][]?> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken,
        string operation = "finance_semantic_backfill") =>
        EmbedInputsAsync(texts, texts, EmbeddingInputType.Document, operation, cancellationToken);

    private async Task<float[][]?> EmbedInputsAsync(IReadOnlyList<string> texts, object input,
        EmbeddingInputType inputType, string operation, CancellationToken cancellationToken)
    {
        if (!IsEnabled) return null;
        if (texts.Count is < 1 or > 50 || texts.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Provide 1–50 nonempty embedding inputs.", nameof(texts));
        var useOpenRouter = options.Value.IsOpenRouterTrial;
        object payload = useOpenRouter
            ? new
            {
                model = Model,
                input,
                dimensions = Dimensions,
                encoding_format = "float",
                input_type = inputType == EmbeddingInputType.Query ? "search_query" : "search_document"
            }
            : new { model = Model, input, dimensions = Dimensions };
        using var request = new HttpRequestMessage(HttpMethod.Post, "embeddings")
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ApiKey);
        using var measurement = new ProviderCallMeasurement(useOpenRouter ? "openrouter" : "openai", operation);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) measurement.HttpError(response.StatusCode);
            response.EnsureSuccessStatusCode();
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            measurement.RecordOpenAiEmbeddingUsage(document.RootElement);
            var data = document.RootElement.GetProperty("data");
            if (data.GetArrayLength() != texts.Count)
                throw new JsonException("Embedding provider returned the wrong number of inputs.");
            var values = new float[texts.Count][];
            var seen = new HashSet<int>();
            foreach (var item in data.EnumerateArray())
            {
                // The legacy single-input caller always has exactly one response.
                var index = texts.Count == 1 && !item.TryGetProperty("index", out _)
                    ? 0 : item.GetProperty("index").GetInt32();
                if (index < 0 || index >= texts.Count || !seen.Add(index))
                    throw new JsonException("Embedding provider returned invalid input indices.");
                var vector = item.GetProperty("embedding").EnumerateArray().Select(x => x.GetSingle()).ToArray();
                if (vector.Any(x => !float.IsFinite(x)))
                    throw new JsonException("Embedding provider returned nonfinite values.");
                // Some routes return the model's native Matryoshka vector even when a width is requested.
                if (useOpenRouter && vector.Length == OpenRouterNativeDimensions)
                    Array.Resize(ref vector, Dimensions);
                if (vector.Length != Dimensions || vector.All(x => x == 0f))
                    throw new JsonException("Embedding provider returned invalid dimensions or values.");
                values[index] = vector;
            }
            measurement.Succeeded();
            return values;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { measurement.Cancelled(); throw; }
        catch (OperationCanceledException)
        { measurement.TimedOut(); throw; }
        catch (JsonException)
        { measurement.InvalidResponse(); throw; }
        catch (KeyNotFoundException)
        { measurement.InvalidResponse(); throw; }
        catch (InvalidOperationException)
        { measurement.InvalidResponse(); throw; }
        catch (HttpRequestException error)
        { if (error.StatusCode is null) measurement.NetworkError(); throw; }
    }

    public static string ToVectorLiteral(float[] values)
    {
        if (values.Length != Dimensions || values.Any(x => !float.IsFinite(x)))
            throw new ArgumentException("Embedding must have 1536 finite dimensions.", nameof(values));
        return "[" + string.Join(',', values.Select(x => x.ToString("R", CultureInfo.InvariantCulture))) + "]";
    }
}
