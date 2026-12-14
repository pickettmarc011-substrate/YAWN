using System.Collections.Immutable;
using System.Globalization;
using Yawn.Core;
using static Yawn.Demo.InvoiceFixture;

namespace Yawn.Demo;

internal enum PaymentOutcome { Committed, Replayed, Duplicate, Blocked }

internal sealed record PaymentEntry(string RequestKey, Term Invoice, Term Vendor, long Cents, DateTimeOffset CommittedAt);
internal sealed record PaymentCheck(Condition Condition, Truth Value, string Basis, IReadOnlyList<string> EvidenceIds);
internal sealed record PaymentResult(
    PaymentOutcome Outcome, PlanNode Payment, DateTimeOffset CheckedAt, ImmutableArray<PaymentCheck> Checks,
    PaymentEntry? Entry, Evaluation GoalEvidence, int LedgerCount)
{
    public int? InvalidatedNodeId => Outcome == PaymentOutcome.Blocked ? Payment.Id : null;
}

internal sealed record PaymentFacts(Observation Authorization, Observation Approval, Observation History, Observation Amount)
{
    public static PaymentFacts At(DateTimeOffset now, long cents)
    {
        var amount = Term.Constant(AmountType, cents.ToString(CultureInfo.InvariantCulture));
        return new(
            Read("vendor-authorized", new("Authorized", [VendorId]), now),
            Read("approval-granted", new("PaymentApproved", [InvoiceId, VendorId, amount]), now),
            Read("ledger-unpaid", new("Unpaid", [InvoiceId]), now),
            Read("invoice-amount", new("PaymentAmount", [InvoiceId, amount]), now));
    }

    private static Observation Read(string id, Condition condition, DateTimeOffset now) =>
        new(id, condition, Truth.Satisfied, "synthetic-payment-fixture", "authority snapshot",
            now, now.AddMinutes(5), $"synthetic-payment-fixture/{id}");
}

internal sealed class PaymentFixture(TimeProvider clock, PaymentFacts initialFacts)
{
    private readonly object gate = new();
    private readonly Dictionary<Term, PaymentEntry> ledger = [];
    private PaymentFacts facts = initialFacts;
    public Condition Goal { get; } = new("Paid", [InvoiceId]);

    public PaymentFacts Facts
    {
        get { lock (gate) return facts; }
        set { lock (gate) facts = value; }
    }

    public PlanningResult Plan(long cents)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cents);
        lock (gate)
        {
            var amount = Term.Constant(AmountType, cents.ToString(CultureInfo.InvariantCulture));
            return ReadSnapshot(clock.GetUtcNow()).Planner.Find(Goal,
                inputs: [new(PaymentContract.Id, "amount", amount)]);
        }
    }

    public PlanCandidate FindReceiptPaymentPlan(long cents) => Plan(cents).Candidates.First(candidate =>
        candidate.Nodes.Any(node => node.ProducerId == ReceiptRuleId) &&
        candidate.Nodes.Any(node => node.Id == candidate.RootId && node.ProducerId == PaymentContract.Id));

    public PaymentResult Execute(PlanCandidate candidate, string requestKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestKey);
        var payment = candidate.Nodes.Single(node => node.Id == candidate.RootId);
        if (payment.Kind != PlanNodeKind.Capability || payment.CapabilityKind != CapabilityKind.Act ||
            payment.ProducerId != PaymentContract.Id || payment.ProducerVersion != PaymentContract.Version ||
            !payment.Condition.Equals(Goal) || payment.Bindings["invoice"] != InvoiceId ||
            payment.Bindings["vendor"] != VendorId || payment.Bindings["amount"].Type != AmountType ||
            payment.Bindings["amount"].IsVariable ||
            !long.TryParse(payment.Bindings["amount"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var cents) ||
            cents <= 0)
            throw new ArgumentException("Expected the active payment plan for the fixture invoice.", nameof(candidate));

        var receiptNode = candidate.Nodes.Single(node => payment.Dependencies.Contains(node.Id) &&
            node.ProducerId == ReceiptRuleId && node.Condition.Equals(new Condition("ReadyForReview", [InvoiceId])));

        // The authorities and simulated ledger share one lock. A fact update can occur
        // before this boundary or after the ledger write, with no gap between check and use.
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var snapshot = ReadSnapshot(now);
            if (ledger.TryGetValue(InvoiceId, out var prior))
            {
                var replay = prior.RequestKey == requestKey && prior.Cents == cents;
                return Result(replay ? PaymentOutcome.Replayed : PaymentOutcome.Duplicate, [], prior, snapshot);
            }

            var review = snapshot.Executor.Verify(candidate with { RootId = receiptNode.Id });
            ImmutableArray<PaymentCheck> checks = [.. PaymentContract.Requires.Select(requirement =>
            {
                var condition = requirement.Bind(payment.Bindings);
                if (condition.Equals(review.Rule.Condition))
                {
                    var evidenceIds = review.Prerequisites.SelectMany(item => item.Evidence.CurrentObservationIds)
                        .Concat(review.GoalEvidence.CurrentObservationIds).Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal).ToArray();
                    var truth = review.Verified ? Truth.Satisfied : Truth.Unknown;
                    return new PaymentCheck(condition, truth,
                        $"{review.Rule.ProducerId}@{review.Rule.ProducerVersion}: premise {review.Premise}", evidenceIds);
                }

                var evidence = snapshot.Evaluator.Evaluate(condition, now);
                return new PaymentCheck(condition, evidence.Value, evidence.Status.ToString(),
                    evidence.CurrentObservationIds);
            })];

            if (checks.Any(check => check.Value != Truth.Satisfied))
                return Result(PaymentOutcome.Blocked, checks, null, snapshot);

            var entry = new PaymentEntry(requestKey, InvoiceId, VendorId, cents, now);
            ledger.Add(entry.Invoice, entry);
            return Result(PaymentOutcome.Committed, checks, entry, ReadSnapshot(now));

            PaymentResult Result(PaymentOutcome outcome, ImmutableArray<PaymentCheck> trace,
                PaymentEntry? entry, InvoiceFixture current) =>
                new(outcome, payment, now, trace, entry, current.Evaluator.Evaluate(Goal, now), ledger.Count);
        }
    }

    private InvoiceFixture ReadSnapshot(DateTimeOffset now)
    {
        Observation[] observations = [facts.Authorization, facts.Approval, facts.History, facts.Amount];
        if (ledger.TryGetValue(InvoiceId, out var entry))
        {
            observations[2] = LedgerObservation("simulated-ledger-history", new("Unpaid", [entry.Invoice]),
                Truth.Unsatisfied, entry);
            observations = [.. observations, LedgerObservation("simulated-ledger-payment", Goal, Truth.Satisfied, entry)];
        }
        return new InvoiceFixture(missingReceipt: false, new FixtureClock(now), observations);
    }

    private static Observation LedgerObservation(string id, Condition condition, Truth value, PaymentEntry entry) =>
        new(id, condition, value, "synthetic-ledger", "ledger read", entry.CommittedAt, null,
            $"synthetic-ledger/{entry.Invoice.Value}/{entry.RequestKey}");
}
