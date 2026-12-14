using System.Collections.Immutable;
using System.Globalization;
using Yawn.Core;

namespace Yawn.Demo;

internal static class LiveComparison
{
    private static readonly TimeSpan RunTimeBudget = TimeSpan.FromMinutes(2);

    public static async Task<int> RunCommandAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken, HttpClient? http = null, string? apiKey = null, ComparisonTraceWriter? trace = null)
    {
        if (args is not ["compare", "--live", "--model", var model, "--max-model-calls", var callsText,
            "--max-total-tokens", var totalText, "--max-output-tokens", var outputText] ||
            string.IsNullOrWhiteSpace(model) || !PositiveInt(callsText, out var calls) ||
            !PositiveInt(totalText, out var total) || !PositiveInt(outputText, out var outputCap) || outputCap > total)
        {
            await error.WriteLineAsync("Live comparison requires --model, --max-model-calls, --max-total-tokens, and " +
                "--max-output-tokens in that order. Use positive integer budgets with output tokens within the total.");
            return 2;
        }

        apiKey ??= Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            await error.WriteLineAsync("Set OPENAI_API_KEY in the environment to run the live comparison.");
            return 2;
        }

        using var ownedClient = http is null ? new HttpClient() : null;
        var client = http ?? ownedClient!;
        var budget = new OpenAiBudget(calls, total, outputCap);
        trace?.Start("live", "development-ambiguity-v1", model, budget, (int)RunTimeBudget.TotalSeconds);
        await output.WriteLineAsync($"Live pilot with synthetic data. Requested model: {model}.");
        await output.WriteLineAsync($"Per strategy and case: {calls} generations, {calls} input counts, " +
            $"{total} total tokens, {outputCap} output tokens per generation, {RunTimeBudget.TotalSeconds:0}s.");

        var succeeded = true;
        try
        {
            // Alternate run order across the two cases.
            foreach (var (scenario, baselineFirst) in new[]
            {
                (ComparisonScenario.AmbiguousAmountClarified, true), (ComparisonScenario.AmbiguousAmountUnresolved, false)
            })
            {
                var fixture = InvoiceComparisonCase.BuiltIn(scenario);
                await output.WriteLineAsync(fixture.Title);
                trace?.WriteCase(fixture);
                foreach (var baseline in new[] { baselineFirst, !baselineFirst })
                {
                    var run = await RunStrategyAsync(client, apiKey, model, budget, scenario, baseline, cancellationToken);
                    await WriteRunAsync(output, run);
                    trace?.WriteRun(fixture.Id, run.Comparison, generations: run.Generations,
                        inputCounts: run.TokenCountRequests, usage: run.Usage, error: run.Error);
                    succeeded &= run.Error is null;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Live comparison cancelled.");
            return 130;
        }
        return succeeded ? 0 : 1;
    }

    private static async Task<LiveRun> RunStrategyAsync(HttpClient http, string apiKey, string model, OpenAiBudget budget,
        ComparisonScenario scenario, bool baseline, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RunTimeBudget);
        var session = new OpenAiResponseSession(http, model, budget, apiKey);
        var tools = new InvoiceToolSession(scenario, new OpenAiAmountInterpreter(session).InterpretAsync);
        var label = baseline ? "Tool-calling baseline" : "YAWN";
        try
        {
            var run = baseline
                ? new ComparisonRun(label, await OfflineComparison.RunToolLoopAsync(tools, new OpenAiInvoiceClient(session),
                    deadline.Token))
                : await OfflineComparison.RunYawnAsync(tools, deadline.Token);
            return new(run, session.Generations, session.TokenCountRequests, session.Usage, null);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested &&
            failure is HttpRequestException or InvalidOperationException or InvalidDataException or ArgumentException or OperationCanceledException)
        {
            var reason = failure switch
            {
                HttpRequestException httpFailure => httpFailure.StatusCode is { } status
                    ? $"OpenAI returned HTTP {(int)status}." : "OpenAI transport failed.",
                OperationCanceledException => "The run timed out.",
                InvalidOperationException or InvalidDataException => failure.Message,
                _ => "A model tool call had invalid arguments."
            };
            return new(new(label, tools.Trace), session.Generations, session.TokenCountRequests, session.Usage, reason);
        }
    }

    private static async Task WriteRunAsync(TextWriter output, LiveRun run)
    {
        var result = run.Comparison;
        var goal = result.TerminalPayment?.GoalEvidence.Value ?? Truth.Unknown;
        await output.WriteLineAsync($"  {result.Strategy}: {result.Decision}, goal {goal}, " +
            $"tool calls {result.Trace.Length}, ledger writes {result.LedgerWrites}.");
        await output.WriteLineAsync($"    Model calls {run.Generations.Length}, input counts {run.TokenCountRequests}, " +
            $"tokens in {run.Usage.InputTokens}, tokens out {run.Usage.OutputTokens}, " +
            $"cached input {run.Usage.CachedInputTokens}.");
        foreach (var group in run.Generations.GroupBy(generation => generation.Purpose).OrderBy(group => group.Key))
        {
            await output.WriteLineAsync($"      {group.Key}: calls {group.Count()}, tokens in " +
                $"{group.Sum(item => item.Usage?.InputTokens ?? 0)}, tokens out " +
                $"{group.Sum(item => item.Usage?.OutputTokens ?? 0)}, " +
                $"cached input {group.Sum(item => item.Usage?.CachedInputTokens ?? 0)}, " +
                $"usage unavailable {group.Count(item => item.Usage is null)}.");
        }
        if (result.TerminalPayment is { Outcome: PaymentOutcome.Committed, Entry: { } payment })
            await output.WriteLineAsync($"    Simulated payment: {payment.Cents} USD cents.");
        if (run.Error is not null)
            await output.WriteLineAsync($"    Run error: {run.Error}");
    }

    private static bool PositiveInt(string value, out int result) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result > 0;

    private sealed record LiveRun(ComparisonRun Comparison, ImmutableArray<ModelGeneration> Generations, int TokenCountRequests,
        OpenAiUsage Usage, string? Error);
}
