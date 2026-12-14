using System.Collections.Immutable;
using System.Globalization;
using Yawn.Core;
using static Yawn.Demo.InvoiceFixture;

namespace Yawn.Demo;

internal enum PaymentOutcome { Committed, Replayed, Duplicate, Blocked, AwaitingApproval, Denied, Suspended }
internal enum ApprovalStatus { Pending, Approved, Denied }
internal enum ReviewRoute { Receipt, Ledger }

internal sealed record ApprovalRequest(
    string Id, Condition Scope, DateTimeOffset RequestedAt, ApprovalStatus Status = ApprovalStatus.Pending,
    DateTimeOffset? DecidedAt = null, string? Reviewer = null);

internal sealed record PaymentEntry(string RequestKey, Term Invoice, Term Vendor, long Cents, DateTimeOffset CommittedAt);
internal sealed record InvoicePaymentCommand(Term Invoice, Term Vendor, long Cents, string RequestKey);
internal sealed record PaymentCheck(Condition Condition, Truth Value, string Basis, IReadOnlyList<string> EvidenceIds);
internal sealed record PaymentResult(
    PaymentOutcome Outcome, PlanNode Payment, DateTimeOffset CheckedAt, ImmutableArray<PaymentCheck> Checks,
    PaymentEntry? Entry, Evaluation GoalEvidence, int LedgerCount, ApprovalRequest? Approval, ReviewResult? Review,
    ImmutableArray<VendorReadAttempt> VendorReads)
{
    public int? InvalidatedNodeId => Outcome is PaymentOutcome.Blocked or PaymentOutcome.Denied ? Payment.Id : null;
}

internal sealed record PaymentRecovery(PaymentResult ReceiptAttempt, PaymentResult? LedgerAttempt);

internal sealed record LedgerReconciliation(long InvoiceCents, long? LedgerCents, DateTimeOffset ReadAt)
{
    public Observation Observe(Observation? currentAmount)
    {
        var amount = Term.Constant(AmountType, InvoiceCents.ToString(CultureInfo.InvariantCulture));
        var sameAmount = currentAmount?.Value == Truth.Satisfied &&
            currentAmount.GroundCondition.Equals(new Condition("PaymentAmount", [InvoiceId, amount]));
        var value = !sameAmount || LedgerCents is null ? Truth.Unknown :
            LedgerCents == InvoiceCents ? Truth.Satisfied : Truth.Unsatisfied;
        return new("ledger-reconciliation", new("LedgerMatched", [InvoiceId]), value, "synthetic-reconciliation-ledger",
            "comparison in USD cents", ReadAt, ReadAt.AddMinutes(5),
            $"synthetic-reconciliation-ledger/{InvoiceId.Value}/{InvoiceCents}/{LedgerCents}");
    }
}

internal sealed record PaymentFacts(
    Observation Authorization, Observation? Approval, Observation History, Observation? Amount,
    LedgerReconciliation Reconciliation, bool ReceiptAvailable = true)
{
    public static PaymentFacts At(DateTimeOffset now, long cents)
    {
        var amount = Term.Constant(AmountType, cents.ToString(CultureInfo.InvariantCulture));
        return new(
            Read("vendor-authorized", new("Authorized", [VendorId]), now),
            Read("approval-granted", new("PaymentApproved", [InvoiceId, VendorId, amount]), now),
            Read("ledger-unpaid", new("Unpaid", [InvoiceId]), now),
            Read("invoice-amount", new("PaymentAmount", [InvoiceId, amount]), now),
            new(cents, cents, now));
    }

    private static Observation Read(string id, Condition condition, DateTimeOffset now) =>
        new(id, condition, Truth.Satisfied, "synthetic-payment-fixture", "authority snapshot",
            now, now.AddMinutes(5), $"synthetic-payment-fixture/{id}");
}

internal sealed class PaymentFixture(TimeProvider clock, PaymentFacts initialFacts)
{
    private readonly object gate = new();
    private readonly Dictionary<Term, PaymentEntry> ledger = [];
    private readonly Dictionary<Condition, ApprovalRequest> approvals = [];
    private PaymentFacts facts = initialFacts;
    public Condition Goal { get; } = new("Paid", [InvoiceId]);

    public PaymentFacts Facts
    {
        get { lock (gate) return facts; }
        set { lock (gate) facts = value; }
    }

    public PlanningResult Plan(long cents, bool includeLedgerContract = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cents);
        lock (gate)
        {
            var amount = Term.Constant(AmountType, cents.ToString(CultureInfo.InvariantCulture));
            return ReadSnapshot(clock.GetUtcNow(), includeLedgerContract: includeLedgerContract).Planner.Find(Goal,
                inputs: [new(PaymentContract.Id, "amount", amount)]);
        }
    }

    public PlanCandidate FindReceiptPaymentPlan(long cents) => FindPaymentCandidate(Plan(cents), ReceiptRuleId);

    internal static PlanCandidate FindPaymentCandidate(PlanningResult planning, string reviewId) =>
        TryFindPaymentCandidate(planning, reviewId) ??
            throw new InvalidOperationException($"No payment candidate uses {reviewId}.");

    internal static PlanCandidate? TryFindPaymentCandidate(PlanningResult planning, string reviewId) =>
        planning.Candidates.FirstOrDefault(candidate =>
        {
            var root = candidate.Nodes.Single(node => node.Id == candidate.RootId);
            return root.ProducerId == PaymentContract.Id && candidate.Nodes.Any(node =>
                root.Dependencies.Contains(node.Id) && node.ProducerId == reviewId);
        });

    public PaymentRecovery ExecuteWithRecovery(PlanningResult planning, string requestKey)
    {
        var receipt = FindPaymentCandidate(planning, ReceiptRuleId);
        var first = Execute(receipt, requestKey);
        if (!CanUseLedgerFallback(first))
            return new(first, null);

        var ledgerPlan = planning.Candidates.FirstOrDefault(candidate => candidate.Nodes.Any(node =>
            node.Id == candidate.RootId && node.ProducerId == PaymentContract.Id &&
            node.Bindings.SequenceEqual(first.Payment.Bindings) &&
            candidate.Nodes.Any(dependency => node.Dependencies.Contains(dependency.Id) && dependency.ProducerId == LedgerId)));
        return new(first, ledgerPlan is null ? null : Execute(ledgerPlan, requestKey));
    }

    internal static bool CanUseLedgerFallback(PaymentResult attempt) =>
        attempt.Outcome == PaymentOutcome.Blocked &&
        attempt.Review is { Producer.ProducerId: ReceiptRuleId } review &&
        review.GoalEvidence.Status != EvidenceStatus.Conflicting && review.GoalEvidence.Value != Truth.Unsatisfied &&
        review.Prerequisites.Any(check => check.Condition.Predicate == "ReceiptMatched" &&
            check.Evidence.Status is EvidenceStatus.Missing or EvidenceStatus.NotCurrent) &&
        review.Prerequisites.All(check => check.Condition.Predicate == "ReceiptMatched" ||
            check.Evidence.Value == Truth.Satisfied) &&
        attempt.Checks.All(check => check.Condition.Predicate == "ReadyForReview" || check.Value == Truth.Satisfied);

    public ApprovalRequest DecideApproval(string id, ApprovalStatus decision, string reviewer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        if (decision is not (ApprovalStatus.Approved or ApprovalStatus.Denied))
            throw new ArgumentOutOfRangeException(nameof(decision));

        lock (gate)
        {
            var request = approvals.Values.SingleOrDefault(item => item.Id == id)
                ?? throw new ArgumentException($"Unknown approval request {id}.", nameof(id));
            if (request.Status == decision && request.Reviewer == reviewer)
                return request;
            if (request.Status != ApprovalStatus.Pending)
                throw new InvalidOperationException("The approval request already has a decision.");

            var now = clock.GetUtcNow();
            if (now < request.RequestedAt)
                throw new InvalidOperationException("The decision time precedes the approval request.");
            var decided = request with { Status = decision, DecidedAt = now, Reviewer = reviewer };
            approvals[request.Scope] = decided;
            return decided;
        }
    }

    public PaymentResult Execute(PlanCandidate candidate, string requestKey, VendorRetrySchedule? vendorRetry = null)
    {
        var payment = candidate.Nodes.Single(node => node.Id == candidate.RootId);
        if (payment.Kind != PlanNodeKind.Capability || payment.CapabilityKind != CapabilityKind.Act ||
            payment.ProducerId != PaymentContract.Id || payment.ProducerVersion != PaymentContract.Version ||
            !payment.Condition.Equals(Goal) || payment.Bindings["invoice"] != InvoiceId ||
            payment.Bindings["vendor"] != VendorId || payment.Bindings["amount"].Type != AmountType ||
            payment.Bindings["amount"].IsVariable ||
            !long.TryParse(payment.Bindings["amount"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var cents) ||
            cents <= 0)
            throw new ArgumentException("Expected the active payment plan for the fixture invoice.", nameof(candidate));

        var reviewNode = candidate.Nodes.Single(node => payment.Dependencies.Contains(node.Id) &&
            node.ProducerId is ReceiptRuleId or LedgerId && node.Condition.Equals(new Condition("ReadyForReview", [InvoiceId])));
        if (reviewNode.Bindings["invoice"] != InvoiceId || reviewNode.Bindings["vendor"] != VendorId)
            throw new ArgumentException("The review must cover the same invoice and vendor as payment.", nameof(candidate));

        return ExecuteAtBoundary(payment, cents, requestKey,
            snapshot => snapshot.Executor.Verify(candidate with { RootId = reviewNode.Id }), vendorRetry);
    }

    public PaymentResult SubmitPayment(InvoicePaymentCommand command, ReviewRoute route)
    {
        if (command.Invoice != InvoiceId || command.Vendor != VendorId || command.Cents <= 0)
            throw new ArgumentException("Expected a positive amount for the fixture invoice and vendor.", nameof(command));
        var bindings = ImmutableSortedDictionary.Create<string, Term>(StringComparer.Ordinal)
            .Add("invoice", command.Invoice)
            .Add("vendor", command.Vendor)
            .Add("amount", Term.Constant(AmountType, command.Cents.ToString(CultureInfo.InvariantCulture)));
        var invocation = new PlanNode(0, Goal, PlanNodeKind.Capability, new(Truth.Unknown, EvidenceStatus.Missing, []),
            $"Direct invocation of guarded payment through {route} review.", [], PaymentContract.Cost,
            PaymentContract.Id, PaymentContract.Version, PaymentContract.Kind, bindings);
        return ExecuteAtBoundary(invocation, command.Cents, command.RequestKey,
            snapshot => snapshot.Executor.VerifyDirect(bindings, route), null);
    }

    private PaymentResult ExecuteAtBoundary(PlanNode payment, long cents, string requestKey,
        Func<InvoiceFixture, ReviewResult> verifyReview, VendorRetrySchedule? vendorRetry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestKey);
        // The authorities and simulated ledger share one lock. A fact update can occur
        // before this boundary or after the ledger write, with no gap between check and use.
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var approvalCondition = PaymentContract.Requires.Single(requirement => requirement.Predicate == "PaymentApproved")
                .Bind(payment.Bindings);
            approvals.TryGetValue(approvalCondition, out var approval);
            ReviewResult? review = null;
            ImmutableArray<VendorReadAttempt> vendorReads = [];
            if (ledger.TryGetValue(InvoiceId, out var prior))
            {
                var replay = prior.RequestKey == requestKey && prior.Cents == cents;
                return Result(replay ? PaymentOutcome.Replayed : PaymentOutcome.Duplicate, [], prior, ReadSnapshot(now));
            }

            Observation? observedAuthorization = null;
            if (vendorRetry is not null)
            {
                vendorReads = vendorRetry.Read(facts.Authorization, now);
                observedAuthorization = vendorReads[^1].Observation;
                if (observedAuthorization is null)
                    return Result(PaymentOutcome.Suspended,
                        [new(new Condition("Authorized", [VendorId]), Truth.Unknown, "Vendor read budget exhausted", [])],
                        null, ReadSnapshot(now));
            }

            var snapshot = ReadSnapshot(now, observedAuthorization);
            review = verifyReview(snapshot);
            ImmutableArray<PaymentCheck> checks = [.. PaymentContract.Requires.Select(requirement =>
            {
                var condition = requirement.Bind(payment.Bindings);
                if (condition.Equals(review.Producer.Condition))
                {
                    var evidenceIds = review.Prerequisites.SelectMany(item => item.Evidence.CurrentObservationIds)
                        .Concat(review.GoalEvidence.CurrentObservationIds).Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal).ToArray();
                    var truth = review.Verified ? Truth.Satisfied : Truth.Unknown;
                    return new PaymentCheck(condition, truth,
                        $"{review.Producer.ProducerId}@{review.Producer.ProducerVersion}: requirements {review.Requirements}",
                        evidenceIds);
                }

                var evidence = snapshot.Evaluator.Evaluate(condition, now);
                return new PaymentCheck(condition, evidence.Value, evidence.Status.ToString(),
                    evidence.CurrentObservationIds);
            })];

            if (approval?.Status == ApprovalStatus.Denied)
                return Result(PaymentOutcome.Denied, checks, null, snapshot);

            if (checks.Any(check => !check.Condition.Equals(approvalCondition) && check.Value != Truth.Satisfied))
                return Result(PaymentOutcome.Blocked, checks, null, snapshot);

            var approvalEvidence = snapshot.Evaluator.Evaluate(approvalCondition, now);
            if (approval?.Status == ApprovalStatus.Pending ||
                approval is null && approvalEvidence.Status == EvidenceStatus.Missing)
            {
                if (approval is null)
                {
                    approval = new($"approval-request-{approvals.Count + 1}", approvalCondition, now);
                    approvals.Add(approvalCondition, approval);
                }
                return Result(PaymentOutcome.AwaitingApproval, checks, null, snapshot);
            }
            if (approvalEvidence.Value != Truth.Satisfied)
                return Result(PaymentOutcome.Blocked, checks, null, snapshot);

            var entry = new PaymentEntry(requestKey, InvoiceId, VendorId, cents, now);
            ledger.Add(entry.Invoice, entry);
            return Result(PaymentOutcome.Committed, checks, entry, ReadSnapshot(now, observedAuthorization));

            PaymentResult Result(PaymentOutcome outcome, ImmutableArray<PaymentCheck> trace,
                PaymentEntry? entry, InvoiceFixture current) =>
                new(outcome, payment, now, trace, entry, current.Evaluator.Evaluate(Goal, now), ledger.Count, approval,
                    review, vendorReads);
        }
    }

    private InvoiceFixture ReadSnapshot(DateTimeOffset now, Observation? observedAuthorization = null,
        bool includeLedgerContract = true)
    {
        var observations = new List<Observation> { observedAuthorization ?? facts.Authorization };
        if (facts.Amount is { } amount)
            observations.Add(amount);
        if (facts.Approval is { } seededApproval)
            observations.Add(seededApproval);
        foreach (var approval in approvals.Values)
        {
            if (approval.DecidedAt is not { } decidedAt)
                continue;
            var granted = approval.Status == ApprovalStatus.Approved;
            observations.Add(new($"{approval.Id}-decision", approval.Scope,
                granted ? Truth.Satisfied : Truth.Unsatisfied, "synthetic-approval-register",
                $"decision recorded for {approval.Reviewer}", decidedAt, granted ? decidedAt.AddMinutes(5) : null,
                $"synthetic-approval-register/{approval.Id}"));
        }

        if (ledger.TryGetValue(InvoiceId, out var entry))
        {
            observations.Add(LedgerObservation("simulated-ledger-history", new("Unpaid", [entry.Invoice]),
                Truth.Unsatisfied, entry));
            observations.Add(LedgerObservation("simulated-ledger-payment", Goal, Truth.Satisfied, entry));
        }
        else
            observations.Add(facts.History);
        return new InvoiceFixture(missingReceipt: !facts.ReceiptAvailable, new FixtureClock(now), observations,
            facts.Reconciliation.Observe(facts.Amount), includeLedgerContract: includeLedgerContract);
    }

    private static Observation LedgerObservation(string id, Condition condition, Truth value, PaymentEntry entry) =>
        new(id, condition, value, "synthetic-ledger", "ledger read", entry.CommittedAt, null,
            $"synthetic-ledger/{entry.Invoice.Value}/{entry.RequestKey}");
}
