using System.Collections.Immutable;
using System.Globalization;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record LiveBatchBudget(int Repeats, int MaxModelCalls, int MaxTotalTokens);

internal static class LiveComparison
{
    private static readonly TimeSpan RunTimeBudget = TimeSpan.FromMinutes(2);
    private enum Strategy { ToolCalling, Yawn, HandCoded }

    public static async Task<int> RunCommandAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken, HttpClient? http = null, string? apiKey = null, ComparisonTraceWriter? trace = null)
    {
        if (args is not ["compare", "--live", "--model", var model, "--max-model-calls", var callsText,
            "--max-total-tokens", var totalText, "--max-output-tokens", var outputText, .. var options] ||
            string.IsNullOrWhiteSpace(model) || !PositiveInt(callsText, out var calls) ||
            !PositiveInt(totalText, out var total) || !PositiveInt(outputText, out var outputCap) || outputCap > total)
        {
            await error.WriteLineAsync("Live comparison requires --model, --max-model-calls, --max-total-tokens, and " +
                "--max-output-tokens in that order. Use positive integer budgets with output tokens within the total.");
            return 2;
        }
        LiveBatchBudget? batch = null;
        var routeChange = false;
        var evaluation = false;
        if (options.Length != 0)
        {
            if (options is not [var suiteOption, "--repeats", var repeatsText, "--max-batch-model-calls", var batchCallsText,
                "--max-batch-total-tokens", var batchTokensText] || !PositiveInt(repeatsText, out var repeats) ||
                !PositiveInt(batchCallsText, out var batchCalls) || !PositiveInt(batchTokensText, out var batchTokens) ||
                suiteOption is not ("--held-out" or "--route-change" or "--evaluation"))
            {
                await error.WriteLineAsync("Live fixture comparison requires --held-out, --route-change or --evaluation, then --repeats, " +
                    "--max-batch-model-calls, and --max-batch-total-tokens in that order with positive integer limits.");
                return 2;
            }
            batch = new(repeats, batchCalls, batchTokens);
            routeChange = suiteOption == "--route-change";
            evaluation = suiteOption == "--evaluation";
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
        var heldOut = batch is null ? null : evaluation ? HeldOutFixtures.LoadEvaluation() : HeldOutFixtures.Load(routeChange);
        var threeWay = routeChange || evaluation;
        Strategy[] strategies = threeWay ? [Strategy.ToolCalling, Strategy.Yawn, Strategy.HandCoded] :
            [Strategy.ToolCalling, Strategy.Yawn];
        var groupLabel = threeWay ? "three-strategy groups" : "pairs";
        var groupName = threeWay ? "group" : "pair";
        var cases = heldOut?.Cases ??
        [
            InvoiceComparisonCase.BuiltIn(ComparisonScenario.AmbiguousAmountClarified),
            InvoiceComparisonCase.BuiltIn(ComparisonScenario.AmbiguousAmountUnresolved)
        ];
        var repetitions = batch?.Repeats ?? 1;
        var plannedGroups = (long)cases.Length * repetitions;
        trace?.Start("live", heldOut?.Version ?? "development-ambiguity-v1", model, budget, (int)RunTimeBudget.TotalSeconds,
            batch, strategies.Length);
        await output.WriteLineAsync(batch is null
            ? $"Live pilot with synthetic data. Requested model: {model}."
            : $"Live fixture comparison of {plannedGroups} {groupLabel}. Requested model: {model}.");
        await output.WriteLineAsync($"Per strategy and case: {calls} generations, {calls} input counts, " +
            $"{total} total tokens, {outputCap} output tokens per generation, {RunTimeBudget.TotalSeconds:0}s.");
        if (batch is not null)
            await output.WriteLineAsync($"Batch limit: {batch.MaxModelCalls} generations, {batch.MaxModelCalls} input counts, " +
                $"{batch.MaxTotalTokens} total tokens.");

        var succeeded = true;
        var budgetStopped = false;
        long attemptedGroups = 0;
        long generationCalls = 0;
        long inputCounts = 0;
        long budgetTokens = 0;
        var runs = new List<(LiveRun Run, bool? Matches)>();
        try
        {
            foreach (var (fixture, repetition) in Enumerable.Range(1, repetitions).SelectMany(number =>
                cases.Select(fixture => (fixture, number))))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Reserve the full limits of every strategy before starting the case.
                var groupCalls = (long)strategies.Length * calls;
                var groupTokens = (long)strategies.Length * total;
                if (batch is not null && (generationCalls + groupCalls > batch.MaxModelCalls ||
                    inputCounts + groupCalls > batch.MaxModelCalls || budgetTokens + groupTokens > batch.MaxTotalTokens))
                {
                    budgetStopped = true;
                    await error.WriteLineAsync($"The remaining batch budget cannot cover another complete {groupName}.");
                    break;
                }

                await output.WriteLineAsync(batch is null ? fixture.Title : $"{fixture.Title} (repeat {repetition})");
                trace?.WriteCase(fixture, repetition);
                var expected = heldOut?.Expectations[fixture.Id];
                for (var offset = 0; offset < strategies.Length; offset++)
                {
                    var strategy = strategies[(int)((attemptedGroups + offset) % strategies.Length)];
                    var run = await RunStrategyAsync(client, apiKey, model, budget, fixture, strategy, cancellationToken);
                    generationCalls += run.Generations.Length;
                    inputCounts += run.TokenCountRequests;
                    budgetTokens += run.BudgetTokens;
                    var matched = expected?.Matches(run.Comparison);
                    runs.Add((run, matched));
                    await WriteRunAsync(output, run);
                    if (matched is not null)
                        await output.WriteLineAsync($"    Held-out expectation: {(matched == true ? "matched" : "mismatch")}");
                    trace?.WriteRun(fixture.Id, run.Comparison, expected, run.Generations,
                        run.TokenCountRequests, run.Usage, run.Error, repetition, run.BudgetTokens);
                    succeeded &= run.Error is null && matched != false;
                }
                attemptedGroups++;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Live comparison cancelled.");
            return 130;
        }
        finally
        {
            if (batch is not null)
                trace?.WriteBatch(plannedGroups, attemptedGroups, strategies.Length, budgetStopped,
                    generationCalls, inputCounts, budgetTokens);
        }
        if (batch is not null)
            await WriteBatchAsync(output, plannedGroups, attemptedGroups, groupLabel, runs);
        return succeeded && !budgetStopped ? 0 : 1;
    }

    private static async Task<LiveRun> RunStrategyAsync(HttpClient http, string apiKey, string model, OpenAiBudget budget,
        InvoiceComparisonCase scenario, Strategy strategy, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RunTimeBudget);
        var session = new OpenAiResponseSession(http, model, budget, apiKey);
        var tools = new InvoiceToolSession(scenario, new OpenAiAmountInterpreter(session).InterpretAsync);
        var label = strategy switch
        {
            Strategy.ToolCalling => "Tool-calling baseline",
            Strategy.Yawn => "YAWN",
            Strategy.HandCoded => "Hand-coded workflow",
            _ => throw new ArgumentOutOfRangeException(nameof(strategy))
        };
        try
        {
            var run = strategy switch
            {
                Strategy.ToolCalling => new ComparisonRun(label, await OfflineComparison.RunToolLoopAsync(tools,
                    new OpenAiInvoiceClient(session), deadline.Token)),
                Strategy.Yawn => await OfflineComparison.RunYawnAsync(tools, deadline.Token),
                Strategy.HandCoded => await OfflineComparison.RunWorkflowAsync(tools, deadline.Token),
                _ => throw new ArgumentOutOfRangeException(nameof(strategy))
            };
            return new(run, session.Generations, session.TokenCountRequests, session.Usage, session.BudgetTokens, null);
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
            return new(new(label, tools.Trace), session.Generations, session.TokenCountRequests, session.Usage,
                session.BudgetTokens, reason);
        }
    }

    private static async Task WriteRunAsync(TextWriter output, LiveRun run)
    {
        var result = run.Comparison;
        var goal = result.TerminalPayment?.GoalEvidence.Value ?? Truth.Unknown;
        await output.WriteLineAsync($"  {result.Strategy}: {result.Decision}, goal {goal}, " +
            $"tool calls {result.Trace.Length}, ledger writes {result.LedgerWrites}.");
        await output.WriteLineAsync($"    Payment guard evaluations: {result.GuardEvaluations}.");
        await output.WriteLineAsync($"    Model calls {run.Generations.Length}, input counts {run.TokenCountRequests}, " +
            $"tokens in {run.Usage.InputTokens}, tokens out {run.Usage.OutputTokens}, " +
            $"cached input {run.Usage.CachedInputTokens}.");
        await WritePurposeTotalsAsync(output, run.Generations);
        if (result.TerminalPayment is { Outcome: PaymentOutcome.Committed, Entry: { } payment })
            await output.WriteLineAsync($"    Simulated payment: {payment.Cents} USD cents.");
        if (run.Error is not null)
            await output.WriteLineAsync($"    Run error: {run.Error}");
    }

    private static async Task WriteBatchAsync(TextWriter output, long plannedGroups, long attemptedGroups,
        string groupLabel, List<(LiveRun Run, bool? Matches)> runs)
    {
        await output.WriteLineAsync($"Batch summary: {attemptedGroups}/{plannedGroups} {groupLabel} attempted.");
        foreach (var strategy in runs.GroupBy(item => item.Run.Comparison.Strategy))
        {
            await output.WriteLineAsync($"  {strategy.Key}: {strategy.Count(item => item.Matches == true)}/{strategy.Count()} " +
                $"expectations matched, {strategy.Count(item => item.Run.Error is not null)} run errors, " +
                $"{strategy.Sum(item => item.Run.Comparison.Trace.Length)} tool calls, " +
                $"{strategy.Sum(item => item.Run.Comparison.GuardEvaluations)} guard evaluations, " +
                $"{strategy.Sum(item => item.Run.Comparison.LedgerWrites)} ledger writes.");
            await WritePurposeTotalsAsync(output, strategy.SelectMany(item => item.Run.Generations));
        }
    }

    private static async Task WritePurposeTotalsAsync(TextWriter output, IEnumerable<ModelGeneration> generations)
    {
        foreach (var group in generations.GroupBy(generation => generation.Purpose).OrderBy(group => group.Key))
        {
            await output.WriteLineAsync($"      {group.Key}: calls {group.Count()}, tokens in " +
                $"{group.Sum(item => item.Usage?.InputTokens ?? 0)}, tokens out " +
                $"{group.Sum(item => item.Usage?.OutputTokens ?? 0)}, " +
                $"cached input {group.Sum(item => item.Usage?.CachedInputTokens ?? 0)}, " +
                $"usage unavailable {group.Count(item => item.Usage is null)}.");
        }
    }

    private static bool PositiveInt(string value, out int result) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result > 0;

    private sealed record LiveRun(ComparisonRun Comparison, ImmutableArray<ModelGeneration> Generations, int TokenCountRequests,
        OpenAiUsage Usage, long BudgetTokens, string? Error);
}
