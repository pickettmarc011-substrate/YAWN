using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record PolicyChangeCase(
    PartialInvoice Invoice, long? ExpectedBefore, long? ExpectedAfter,
    EligibilityResult PreviousRule, EligibilityResult WhilePending, EligibilityResult ReplacementRule,
    long? BaselineQuote, long? WorkflowQuote, long? UnchangedWorkflowQuote)
{
    public bool YawnMatches => ReplacementRule.QuoteCents == ExpectedAfter;
    public bool BaselineMatches => BaselineQuote == ExpectedAfter;
    public bool WorkflowMatches => WorkflowQuote == ExpectedAfter;
    public bool UnchangedWorkflowMatches => UnchangedWorkflowQuote == ExpectedAfter;
}

internal sealed record PolicyChangeReport(
    string Mode, PartialPaymentPolicy PreviousPolicy, PartialPaymentPolicy RevisedPolicy,
    PartialRuleProposal Proposal, string ProposalDigest, PublicationStatus Status, RuleApproval? Approval,
    ImmutableArray<PublicationEvent> PreviousHistory, ImmutableArray<PublicationEvent> ReplacementHistory,
    ImmutableArray<ValidationCheck> Validation, int ProposalCalls, int BaselineDecisionCalls,
    int WarmYawnModelCalls, int WorkflowRequirementEdits, ImmutableArray<PolicyChangeCase> Cases,
    string? RequestedModel, ImmutableArray<ModelGeneration> Generations, string? BuildVersion);

internal static class PartialPolicyChangeTrial
{
    internal static readonly ImmutableArray<string> StandardRequirements =
        [PartialPaymentDomain.Linked, PartialPaymentDomain.Authorized, PartialPaymentDomain.Confirmed, PartialPaymentDomain.Allowed];

    private static readonly (PartialInvoice Invoice, long? Before, long? After)[] HeldOut =
    [
        (new("revision-1", "V-108", 13, 4, 900), 3_600, 3_600),
        (new("revision-2", "V-113", 18, 11, 340), 3_740, 3_740),
        (new("revision-3", "V-120", 10, 9, 510, WarehouseCorroboration: Truth.Unknown), 4_590, null),
        (new("revision-4", "V-141", 5, 2, 730, WarehouseCorroboration: Truth.Unsatisfied), 1_460, null),
        (new("revision-5", "V-162", 21, 7, 780, Authorization: Truth.Unsatisfied), null, null),
        (new("revision-6", "V-175", 16, 3, 640, PolicyApplies: false), null, null)
    ];

    private static readonly JsonSerializerOptions RecordOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task<PolicyChangeReport> RunAsync(bool scriptedApproval, CancellationToken cancellationToken,
        OpenAiPartialPolicyClient? live = null)
    {
        var clock = new FixtureClock(InvoiceFixture.PlanningTime);
        var scripted = new ScriptedPartialPolicyClient();
        var previous = PartialPaymentPolicy.Initial;
        var revised = PartialPaymentPolicy.Corroborated;
        var oldRule = new PartialRulePublication(scripted.Propose(previous), previous, clock);
        oldRule.Validate();
        oldRule.Publish(DemoApproval(oldRule));
        var oldResults = HeldOut.Select(item => oldRule.Evaluate(PartialPaymentDomain.Inspect(item.Invoice, previous, clock.Now))).ToArray();

        clock.Now = clock.Now.AddMinutes(1);
        oldRule.ReplacePolicy(revised);
        var proposal = live is null ? scripted.Propose(revised) : await live.ProposeAsync(revised, cancellationToken);
        var replacement = new PartialRulePublication(proposal, revised, clock);
        replacement.Validate();
        var snapshots = HeldOut.Select(item => PartialPaymentDomain.Inspect(item.Invoice, revised, clock.Now)).ToArray();
        var whilePending = snapshots.Select(replacement.Evaluate).ToArray();
        if (scriptedApproval && replacement.Status == PublicationStatus.Validated)
            replacement.Publish(DemoApproval(replacement));

        var cases = ImmutableArray.CreateBuilder<PolicyChangeCase>(HeldOut.Length);
        for (var index = 0; index < HeldOut.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (invoice, before, after) = HeldOut[index];
            var snapshot = snapshots[index];
            var originalWorkflow = PartialPaymentDomain.EvaluatePolicy(snapshot, permitsPartial: true);
            var revisedWorkflow = PartialPaymentDomain.EvaluatePolicy(snapshot, permitsPartial: true, requiresCorroboration: true);
            var baseline = live is null ? scripted.Decide(snapshot).QuoteCents :
                await live.DecideAsync(snapshot, cancellationToken);
            cases.Add(new(invoice, before, after, oldResults[index], whilePending[index], replacement.Evaluate(snapshot),
                baseline, revisedWorkflow.QuoteCents, originalWorkflow.QuoteCents));
        }

        return new(live is null ? "offline scripted" : "live", previous, revised,
            replacement.Proposal, PartialRuleJson.Digest(replacement.Proposal), replacement.Status, replacement.Approval,
            oldRule.History, replacement.History, replacement.Checks, 1, cases.Count, 0, 1, cases.MoveToImmutable(),
            live?.Model, live?.Generations ?? [],
            typeof(PartialPolicyChangeTrial).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

        RuleApproval DemoApproval(PartialRulePublication rule) =>
            new("scripted-demo-reviewer", RuleReviewKind.ScriptedDemo, PartialRuleJson.Digest(rule.Proposal), clock.Now);
    }

    public static async Task<int> RunCommandAsync(string[] args, TextWriter output, TextWriter error)
    {
        var recordPath = args is [.., "--record", var path] ? path : null;
        var command = recordPath is null ? args : args[..^2];
        var scriptedApproval = command is [.., "--scripted-approval"];
        if (scriptedApproval)
            command = command[..^1];
        var live = command is ["learn", "--policy-change", "--live", "--model", _, "--max-total-tokens", _];
        if (command is not ["learn", "--policy-change", "--offline"] &&
            (!live || string.IsNullOrWhiteSpace(command[4]) || !int.TryParse(command[6], out var max) || max < 512))
        {
            error.WriteLine("Use learn --policy-change --offline or learn --policy-change --live --model MODEL --max-total-tokens N. " +
                "Optionally append --scripted-approval and --record NEW_FILE.");
            return 2;
        }

        try
        {
            using var record = recordPath is null ? null :
                new FileStream(recordPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var http = new HttpClient();
            var client = live ? new OpenAiPartialPolicyClient(http, command[4], int.Parse(command[6]), HeldOut.Length + 1) : null;
            var report = await RunAsync(scriptedApproval, cancellation.Token, client);
            if (record is not null)
                await JsonSerializer.SerializeAsync(record, report, RecordOptions, cancellation.Token);

            output.WriteLine($"Policy-change trial ({report.Mode}).");
            output.WriteLine($"Prior rule {report.PreviousHistory[^1].Status}; replacement {report.Status}.");
            output.WriteLine($"Replacement validation: {report.Validation.Count(check => check.Passed)}/{report.Validation.Length} passed.");
            output.WriteLine($"Baseline: {report.Cases.Count(item => item.BaselineMatches)}/{report.Cases.Length} correct, " +
                $"{report.BaselineDecisionCalls} decisions.");
            output.WriteLine($"Hand-coded workflow: {report.Cases.Count(item => item.UnchangedWorkflowMatches)}/{report.Cases.Length} " +
                $"before and {report.Cases.Count(item => item.WorkflowMatches)}/{report.Cases.Length} after one requirement edit.");
            if (report.Status == PublicationStatus.Published)
                output.WriteLine($"YAWN: {report.Cases.Count(item => item.YawnMatches)}/{report.Cases.Length} correct, " +
                    $"one replacement proposal and {report.WarmYawnModelCalls} model calls on replay.");
            foreach (var group in report.Generations.GroupBy(item => item.Purpose))
                output.WriteLine($"{group.Key}: {group.Sum(item => item.Usage?.InputTokens)} input and " +
                    $"{group.Sum(item => item.Usage?.OutputTokens)} output tokens.");
            return report.Status == PublicationStatus.Rejected ||
                report.Cases.Any(item => item.PreviousRule.QuoteCents != item.ExpectedBefore || !item.WorkflowMatches ||
                    (report.Status == PublicationStatus.Published && !item.YawnMatches)) ? 1 : 0;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            error.WriteLine(failure.Message);
            return 2;
        }
    }
}
