using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Yawn.Demo;

internal sealed record OpenAiBudget(int MaxModelCalls, int MaxTotalTokens, int MaxOutputTokensPerCall);
internal sealed record OpenAiUsage(long InputTokens = 0, long OutputTokens = 0, long CachedInputTokens = 0);

// One instance holds one comparison run's Responses transcript and budget.
internal sealed class OpenAiInvoiceClient : IModelClient
{
    private static readonly Uri Responses = new("https://api.openai.com/v1/responses");
    private static readonly Uri CountInputTokens = new("https://api.openai.com/v1/responses/input_tokens");
    private const string Instructions = """
        Work only on the synthetic YAWN invoice. Use the inspection and payment tools to pursue Paid(INV-1042).
        Base tool arguments on the evidence returned by tools. The payment tool enforces receipt review, current
        authorization, approval for the vendor and amount, an established amount, and a known unpaid status.
        If inspection has no verified amount, use the amount interpretation tool. Stop if clarification does not
        establish the balance. After a terminal payment decision, stop. Report the evidence-based outcome.
        """;

    private readonly HttpClient http;
    private readonly string apiKey;
    private readonly string model;
    private readonly OpenAiBudget budget;
    private readonly List<object> input = [new { role = "user", content = "Reconcile synthetic invoice INV-1042." }];
    private readonly HashSet<string> callIds = new(StringComparer.Ordinal);
    private (string Id, InvoiceToolCall Call)? pending;
    private long reservedOrUsedTokens;
    private bool completed;
    private int inFlight;

    public OpenAiInvoiceClient(HttpClient http, string model, OpenAiBudget budget, string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (budget.MaxModelCalls < 1 || budget.MaxTotalTokens < 1 || budget.MaxOutputTokensPerCall < 1)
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

    public async Task<InvoiceToolCall?> ChooseToolAsync(
        IReadOnlyList<InvoiceToolExchange> trace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref inFlight, 1) != 0)
            throw new InvalidOperationException("A model turn is already in progress.");
        try
        {
            return await ChooseAsync(trace, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref inFlight, 0);
        }
    }

    private async Task<InvoiceToolCall?> ChooseAsync(
        IReadOnlyList<InvoiceToolExchange> trace, CancellationToken cancellationToken)
    {
        if (completed)
            return null;
        if (ModelCalls >= budget.MaxModelCalls || TokenCountRequests >= budget.MaxModelCalls)
            throw new InvalidOperationException("The OpenAI call budget is exhausted.");
        var remaining = budget.MaxTotalTokens - reservedOrUsedTokens;
        if (remaining < budget.MaxOutputTokensPerCall)
            throw new InvalidOperationException("The OpenAI token budget is exhausted.");

        List<object> nextInput = [.. input];
        if (pending is { } previous)
        {
            if (trace.Count != callIds.Count || trace[^1].Call != previous.Call)
                throw new InvalidOperationException("The last tool result does not match the outstanding model call.");
            nextInput.Add(new
            {
                type = "function_call_output",
                call_id = previous.Id,
                output = InvoiceToolWire.WriteResult(trace[^1])
            });
        }
        else if (trace.Count != 0)
            throw new InvalidOperationException("Start a fresh adapter for each comparison run.");

        var request = new Dictionary<string, object>
        {
            ["model"] = model,
            ["instructions"] = Instructions,
            ["input"] = nextInput,
            ["tools"] = InvoiceToolWire.Tools,
            ["parallel_tool_calls"] = false
        };
        TokenCountRequests++;
        using var count = await PostAsync(CountInputTokens, request, cancellationToken);
        var estimatedInput = InvoiceToolWire.ReadTokenCount(count.RootElement, "input_tokens");
        var reservation = (long)estimatedInput + budget.MaxOutputTokensPerCall;
        if (reservation > remaining)
            throw new InvalidOperationException("The next OpenAI response would exceed the token budget.");

        request["max_output_tokens"] = budget.MaxOutputTokensPerCall;
        request["store"] = false;
        request["include"] = new[] { "reasoning.encrypted_content" };
        // Keep the reservation if a generation request fails without reporting usage.
        var priorBudget = reservedOrUsedTokens;
        reservedOrUsedTokens += reservation;
        ModelCalls++;
        using var response = await PostAsync(Responses, request, cancellationToken);
        var body = response.RootElement;
        var usage = InvoiceToolWire.ReadUsage(InvoiceToolWire.Property(body, "usage", JsonValueKind.Object));
        reservedOrUsedTokens = priorBudget + usage.InputTokens + usage.OutputTokens;
        Usage = new(Usage.InputTokens + usage.InputTokens, Usage.OutputTokens + usage.OutputTokens,
            Usage.CachedInputTokens + usage.CachedInputTokens);
        if (reservedOrUsedTokens > budget.MaxTotalTokens || usage.OutputTokens > budget.MaxOutputTokensPerCall)
            throw new InvalidDataException("The OpenAI response exceeded the configured token budget.");
        if (InvoiceToolWire.Text(body, "status") != "completed")
            throw new InvalidDataException("OpenAI returned an incomplete model turn.");

        var output = InvoiceToolWire.Property(body, "output", JsonValueKind.Array).EnumerateArray();
        (string Id, InvoiceToolCall Call)? chosen = null;
        foreach (var item in output)
        {
            var kind = InvoiceToolWire.Text(item, "type");
            if (kind == "function_call")
            {
                if (chosen is not null)
                    throw new InvalidDataException("Expected at most one model tool call.");
                chosen = InvoiceToolWire.ReadCall(item);
            }
            else if (kind is not ("reasoning" or "message"))
                throw new InvalidDataException("OpenAI returned an unsupported output item.");
            nextInput.Add(item.Clone());
        }
        if (chosen is { } selected && !callIds.Add(selected.Id))
            throw new InvalidDataException("OpenAI reused a tool call ID.");

        input.Clear();
        input.AddRange(nextInput);
        pending = chosen;
        completed = chosen is null;
        return chosen?.Call;
    }

    private async Task<JsonDocument> PostAsync(Uri endpoint, Dictionary<string, object> body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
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
