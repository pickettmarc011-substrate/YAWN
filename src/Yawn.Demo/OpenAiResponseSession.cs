using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Yawn.Demo;

internal sealed record OpenAiBudget(int MaxModelCalls, int MaxTotalTokens, int MaxOutputTokensPerCall);
internal sealed record OpenAiUsage(long InputTokens = 0, long OutputTokens = 0, long CachedInputTokens = 0);
internal enum ModelPurpose { ToolSelection, Interpretation, FinalReport, RuleProposal, PolicyDecision }
internal sealed record ModelGeneration(
    int Number, ModelPurpose Purpose, int CountedInputTokens, int OutputTokenCap,
    OpenAiUsage? Usage, string? ResponseModel, bool ResponseCompleted);

// Tool selection and interpretation share this budget within one strategy run.
internal sealed class OpenAiResponseSession
{
    private static readonly Uri Responses = new("https://api.openai.com/v1/responses");
    private static readonly Uri CountInputTokens = new("https://api.openai.com/v1/responses/input_tokens");
    private readonly HttpClient http;
    private readonly string apiKey;
    private readonly string model;
    private readonly OpenAiBudget budget;
    private long reservedOrUsedTokens;
    private int inFlight;

    public OpenAiResponseSession(HttpClient http, string model, OpenAiBudget budget, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (budget.MaxModelCalls < 1 || budget.MaxOutputTokensPerCall < 1 || budget.MaxTotalTokens < budget.MaxOutputTokensPerCall)
            throw new ArgumentOutOfRangeException(nameof(budget));
        apiKey ??= Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Set OPENAI_API_KEY before constructing a live adapter.");

        this.http = http;
        this.apiKey = apiKey;
        this.model = model;
        this.budget = budget;
    }

    public int ModelCalls { get; private set; }
    public int TokenCountRequests { get; private set; }
    public OpenAiUsage Usage { get; private set; } = new();
    public long BudgetTokens => reservedOrUsedTokens;
    public ImmutableArray<ModelGeneration> Generations { get; private set; } = [];

    public async Task<JsonElement> GenerateAsync(Dictionary<string, object> parameters,
        ModelPurpose purpose, bool preserveReasoning, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref inFlight, 1) != 0)
            throw new InvalidOperationException("An OpenAI generation is already in progress for this run.");
        try
        {
            return await GenerateTurnAsync(parameters, purpose, preserveReasoning, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref inFlight, 0);
        }
    }

    private async Task<JsonElement> GenerateTurnAsync(Dictionary<string, object> parameters,
        ModelPurpose purpose, bool preserveReasoning, CancellationToken cancellationToken)
    {
        if (ModelCalls >= budget.MaxModelCalls || TokenCountRequests >= budget.MaxModelCalls)
            throw new InvalidOperationException("The OpenAI call budget is exhausted.");
        var remaining = budget.MaxTotalTokens - reservedOrUsedTokens;
        if (remaining < budget.MaxOutputTokensPerCall)
            throw new InvalidOperationException("The OpenAI token budget is exhausted.");

        var request = new Dictionary<string, object>(parameters) { ["model"] = model };
        TokenCountRequests++;
        using var count = await PostAsync(CountInputTokens, request, cancellationToken);
        var estimatedInput = InvoiceToolWire.ReadTokenCount(count.RootElement, "input_tokens");
        var reservation = (long)estimatedInput + budget.MaxOutputTokensPerCall;
        if (reservation > remaining)
            throw new InvalidOperationException("The next OpenAI response would exceed the token budget.");

        request["max_output_tokens"] = budget.MaxOutputTokensPerCall;
        request["store"] = false;
        if (preserveReasoning)
            request["include"] = new[] { "reasoning.encrypted_content" };
        cancellationToken.ThrowIfCancellationRequested();
        // Keep the reservation if a generation request fails without reporting usage.
        var priorBudget = reservedOrUsedTokens;
        reservedOrUsedTokens += reservation;
        ModelCalls++;
        OpenAiUsage? usage = null;
        string? responseModel = null;
        var completed = false;
        try
        {
            using var response = await PostAsync(Responses, request, cancellationToken);
            var body = response.RootElement;
            usage = InvoiceToolWire.ReadUsage(InvoiceToolWire.Property(body, "usage", JsonValueKind.Object));
            reservedOrUsedTokens = priorBudget + usage.InputTokens + usage.OutputTokens;
            Usage = new(Usage.InputTokens + usage.InputTokens, Usage.OutputTokens + usage.OutputTokens,
                Usage.CachedInputTokens + usage.CachedInputTokens);
            if (body.TryGetProperty("model", out var returnedModel) && returnedModel.ValueKind == JsonValueKind.String)
                responseModel = returnedModel.GetString();
            if (reservedOrUsedTokens > budget.MaxTotalTokens || usage.OutputTokens > budget.MaxOutputTokensPerCall)
                throw new InvalidDataException("The OpenAI response exceeded the configured token budget.");
            if (InvoiceToolWire.Text(body, "status") != "completed")
                throw new InvalidDataException("OpenAI returned an incomplete model turn.");
            var result = InvoiceToolWire.Property(body, "output", JsonValueKind.Array).Clone();
            completed = true;
            return result;
        }
        finally
        {
            Generations = Generations.Add(new(ModelCalls, purpose, estimatedInput, budget.MaxOutputTokensPerCall,
                usage, responseModel, completed));
        }
    }

    private async Task<JsonDocument> PostAsync(Uri endpoint, Dictionary<string, object> body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        try
        {
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("OpenAI returned invalid JSON.");
        }
    }
}
