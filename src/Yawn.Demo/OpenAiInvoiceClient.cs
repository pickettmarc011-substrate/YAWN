namespace Yawn.Demo;

// One instance holds one tool-calling transcript. Its interpreter shares the same session budget.
internal sealed class OpenAiInvoiceClient(OpenAiResponseSession session) : IModelClient
{
    internal const string Instructions = """
        Work only on the synthetic YAWN invoice. Use the inspection and payment tools to pursue Paid(INV-1042).
        Base tool arguments on the evidence returned by tools. The payment tool enforces receipt review, current
        authorization, approval for the vendor and amount, an established amount, and a known unpaid status.
        Prefer receipt review where a receipt is available. If the receipt tool permits ledger fallback after the receipt
        becomes unavailable, try ledger submission once for the same amount. Use the ledger route if inspection shows an
        unavailable receipt and current matching ledger evidence. Stop on explicit denial or a failed ledger check.
        If inspection has no verified amount, use the amount interpretation tool. Stop if clarification does not
        establish the balance. After a terminal payment decision, stop. Report the evidence-based outcome.
        """;

    private readonly List<object> input = [new { role = "user", content = "Reconcile synthetic invoice INV-1042." }];
    private readonly HashSet<string> callIds = new(StringComparer.Ordinal);
    private (string Id, InvoiceToolCall Call)? pending;
    private bool completed;
    private int inFlight;

    public OpenAiInvoiceClient(HttpClient http, string model, OpenAiBudget budget, string? apiKey = null)
        : this(new OpenAiResponseSession(http, model, budget, apiKey)) { }

    public int ModelCalls => session.ModelCalls;
    public int TokenCountRequests => session.TokenCountRequests;
    public OpenAiUsage Usage => session.Usage;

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
            ["instructions"] = Instructions,
            ["input"] = nextInput,
            ["tools"] = InvoiceToolWire.Tools,
            ["parallel_tool_calls"] = false
        };
        var purpose = trace.LastOrDefault() switch
        {
            { Call: InvoiceToolCall.SubmitReceiptPayment, Payment: { } payment } when PaymentFixture.CanUseLedgerFallback(payment)
                => ModelPurpose.ToolSelection,
            { Payment.Outcome: not PaymentOutcome.AwaitingApproval } => ModelPurpose.FinalReport,
            { Interpretation.Status: AmountInterpretationStatus.NeedsClarification or AmountInterpretationStatus.Rejected }
                => ModelPurpose.FinalReport,
            _ => ModelPurpose.ToolSelection
        };
        var output = await session.GenerateAsync(request, purpose, preserveReasoning: true, cancellationToken);
        (string Id, InvoiceToolCall Call)? chosen = null;
        foreach (var item in output.EnumerateArray())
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
            nextInput.Add(item);
        }
        if (chosen is { } selected && !callIds.Add(selected.Id))
            throw new InvalidDataException("OpenAI reused a tool call ID.");

        input.Clear();
        input.AddRange(nextInput);
        pending = chosen;
        completed = chosen is null;
        return chosen?.Call;
    }

}
