using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yawn.Core;
using static Yawn.Demo.InvoiceFixture;

namespace Yawn.Demo;

internal sealed record LearningCaseResult(string Phase, string Invoice, string Vendor, int ReceivedUnits,
    string Strategy, EligibilityResult Result, int ScriptedModelCalls, int WorkflowEdits);
internal sealed record GuardProbe(string Scenario, PaymentOutcome Outcome, int LedgerWrites, Truth Paid,
    ImmutableArray<PaymentCheck> Checks);
internal sealed record LearningTrialReport(
    PartialPaymentPolicy InitialPolicy, PartialPaymentPolicy CurrentPolicy, PartialRuleProposal Proposal,
    string ProposalDigest, int ScriptedProposalCalls, PublicationStatus Status, ImmutableArray<PublicationEvent> History,
    ImmutableArray<ValidationCheck> Validation, RuleApproval? Approval, EligibilityResult ProposedProbe,
    EligibilityResult ValidatedProbe, ImmutableArray<LearningCaseResult> Cases, ImmutableArray<GuardProbe> GuardProbes);

internal sealed class ScriptedPartialPolicyClient
{
    private const string Name = "scripted-offline-model-v1";
    public int ProposalCalls { get; private set; }
    public int DecisionCalls { get; private set; }

    public string Propose(PartialPaymentPolicy authority)
    {
        ProposalCalls++;
        var requires = PartialPolicyChangeTrial.StandardRequirements;
        if (authority.Text.Contains(PartialPaymentPolicy.CorroborationClause, StringComparison.Ordinal))
            requires = requires.Add(PartialPaymentDomain.Corroborated);
        return PartialRuleJson.Write(new("confirmed-partial-receipt", authority.Version, authority.Reference,
            authority.Digest, Name, requires, PartialPaymentDomain.Eligible));
    }

    public EligibilityResult Decide(PartialSnapshot evidence)
    {
        DecisionCalls++;
        var text = evidence.Policy.Text;
        return PartialPaymentDomain.EvaluatePolicy(evidence,
            text.Contains(PartialPaymentPolicy.PermitClause, StringComparison.Ordinal),
            text.Contains(PartialPaymentPolicy.CorroborationClause, StringComparison.Ordinal));
    }
}

internal static class PartialLearningTrial
{
    public static LearningTrialReport Run(bool scriptedApproval)
    {
        var clock = new FixtureClock(PlanningTime);
        var initial = PartialPaymentPolicy.Initial;
        var model = new ScriptedPartialPolicyClient();
        var publication = new PartialRulePublication(model.Propose(initial), initial, clock);
        var cases = ImmutableArray.CreateBuilder<LearningCaseResult>();
        var probes = ImmutableArray.CreateBuilder<GuardProbe>();
        var proposalDigest = PartialRuleJson.Digest(publication.Proposal);

        var proposed = publication.Evaluate(PartialPaymentDomain.Inspect(HeldOut[0], initial, clock.Now));
        RunPhase("cold");
        publication.Validate();
        var validated = publication.Evaluate(PartialPaymentDomain.Inspect(HeldOut[0], initial, clock.Now));
        if (scriptedApproval && publication.Status == PublicationStatus.Validated)
        {
            clock.Now = clock.Now.AddMinutes(1);
            publication.Publish(new("scripted-demo-reviewer", RuleReviewKind.ScriptedDemo, proposalDigest, clock.Now));
            RunPhase("warm");
            var quote = cases.First(item => item.Phase == "warm" && item.Strategy == "YAWN" && item.Result.QuoteCents is not null)
                .Result.QuoteCents!.Value;
            var facts = PaymentFacts.At(clock.Now, quote);
            Probe("missing approval", facts with { Approval = null }, quote);
            Probe("approval scoped to a different amount", facts with
            {
                Approval = PaymentFacts.At(clock.Now, quote + 1).Approval
            }, quote);
            Probe("suspended vendor", facts with { Authorization = facts.Authorization with { Value = Truth.Unsatisfied } }, quote);
            Probe("unknown payment history", facts with { History = facts.History with { Value = Truth.Unknown } }, quote);

            publication.ReplacePolicy(PartialPaymentPolicy.Replacement);
            RunPhase("retired");
        }

        return new(initial, publication.CurrentPolicy, publication.Proposal, proposalDigest, model.ProposalCalls, publication.Status,
            publication.History, publication.Checks, publication.Approval, proposed, validated, cases.ToImmutable(), probes.ToImmutable());

        void RunPhase(string phase)
        {
            foreach (var invoice in HeldOut)
            {
                var snapshot = PartialPaymentDomain.Inspect(invoice, publication.CurrentPolicy, clock.Now);
                var before = model.DecisionCalls;
                var baseline = model.Decide(snapshot);
                cases.Add(new(phase, invoice.Id, invoice.VendorId, invoice.ReceivedUnits, "Scripted baseline", baseline,
                    model.DecisionCalls - before, 0));
                cases.Add(new(phase, invoice.Id, invoice.VendorId, invoice.ReceivedUnits, "Hand-coded workflow",
                    PartialPaymentDomain.EvaluatePolicy(snapshot, snapshot.Policy.PermitsPartialPayment), 0, 0));
                cases.Add(new(phase, invoice.Id, invoice.VendorId, invoice.ReceivedUnits, "YAWN",
                    publication.Evaluate(snapshot), 0, 0));
            }
        }

        void Probe(string scenario, PaymentFacts facts, long quote)
        {
            var fixture = new PaymentFixture(clock, facts);
            var result = fixture.SubmitPayment(new(InvoiceId, VendorId, quote, "learn-guard-probe"), ReviewRoute.Receipt);
            probes.Add(new(scenario, result.Outcome, result.LedgerCount, result.GoalEvidence.Value, result.Checks));
        }
    }

    public static int RunCommand(string[] args, TextWriter output, TextWriter error)
    {
        var recordPath = args is [.., "--record", var path] ? path : null;
        var command = recordPath is null ? args : args[..^2];
        if (command is not (["learn", "--offline"] or ["learn", "--offline", "--scripted-approval"]))
        {
            error.WriteLine("Choose --offline with optional --scripted-approval and --record followed by a new file path.");
            return 2;
        }

        try
        {
            using var record = recordPath is null ? null :
                new FileStream(recordPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            var report = Run(scriptedApproval: command.Length == 3);
            output.WriteLine("Offline partial-payment rule trial.");
            output.WriteLine($"Proposal: {report.Proposal.Id}@{report.Proposal.Version}, policy {report.InitialPolicy.Reference}, " +
                $"{report.ScriptedProposalCalls} scripted proposal call.");
            output.WriteLine($"Eligibility before approval: proposed {report.ProposedProbe.Eligibility}, " +
                $"validated {report.ValidatedProbe.Eligibility}.");
            foreach (var change in report.History)
                output.WriteLine($"  {change.Status}: {change.Detail}");
            foreach (var phase in report.Cases.GroupBy(item => item.Phase))
            {
                output.WriteLine($"  {phase.Key}:");
                foreach (var strategy in phase.GroupBy(item => item.Strategy))
                    output.WriteLine($"    {strategy.Key}: {strategy.Count(item => item.Result.Eligibility == Truth.Satisfied)}" +
                        $"/{strategy.Count()} eligible, {strategy.Sum(item => item.ScriptedModelCalls)} scripted decision calls, " +
                        $"{strategy.Sum(item => item.WorkflowEdits)} workflow edits during replay.");
            }
            foreach (var guard in report.GuardProbes)
                output.WriteLine($"  Payment guard, {guard.Scenario}: {guard.Outcome}, ledger writes {guard.LedgerWrites}.");

            if (record is not null)
            {
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    WriteIndented = true,
                    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
                };
                JsonSerializer.Serialize(record, report, options);
            }
            return report.Status == PublicationStatus.Rejected || report.GuardProbes.Any(probe => probe.LedgerWrites != 0) ? 1 : 0;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error.WriteLine(failure.Message);
            return 2;
        }
    }

    private static readonly PartialInvoice[] HeldOut =
    [
        new("held-partial-north", "V-31", 12, 8, 1_875),
        new("held-partial-west", "V-62", 5, 2, 2_750),
        new("held-partial-suspended", "V-77", 11, 7, 820, Authorization: Truth.Unsatisfied)
    ];
}
