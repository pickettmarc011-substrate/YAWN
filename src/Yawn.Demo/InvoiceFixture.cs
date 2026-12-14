using Yawn.Core;

namespace Yawn.Demo;

internal sealed class InvoiceFixture
{
    internal const string Invoice = "invoice";
    internal const string Vendor = "vendor";
    internal const string AmountType = "usd-cents";
    internal static readonly Term InvoiceId = Term.Constant(Invoice, "INV-1042");
    internal static readonly Term VendorId = Term.Constant(Vendor, "V-7");
    private static readonly Term I = Term.Variable(Invoice, "invoice");
    private static readonly Term V = Term.Variable(Vendor, "vendor");
    internal static readonly DateTimeOffset PlanningTime = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    internal const string VendorCheckId = "check-vendor-register";
    internal const string ReceiptRuleId = "receipt-review";
    internal const string LedgerId = "compare-ledger";
    internal const string ReceiptCompositeId = "review-receipt";
    internal static readonly CapabilityContract VendorCheck = new(VendorCheckId, 1, CapabilityKind.Observe,
        [new("vendor", Vendor)], [], [new("Authorized", [V])]);
    internal static readonly RuleDefinition ReceiptRule = new(ReceiptRuleId, 1,
        [new("invoice", Invoice), new("vendor", Vendor)],
        new Expression.And(new Expression.Atom(new("InvoiceVendor", [I, V])),
            new Expression.And(new Expression.Atom(new("Authorized", [V])),
                new Expression.Atom(new("ReceiptMatched", [I])))),
        new("ReadyForReview", [I]));
    internal static readonly CapabilityContract ReceiptComposite = new(ReceiptCompositeId, 1, CapabilityKind.Composite,
        [new("invoice", Invoice), new("vendor", Vendor)],
        [new("InvoiceVendor", [I, V]), new("ReceiptMatched", [I])],
        [new("ReadyForReview", [I])]);
    private static readonly Term Amount = Term.Variable(AmountType, "amount");
    internal static readonly CapabilityContract PaymentContract = new(
        "simulate-payment", 1, CapabilityKind.Act,
        [new("invoice", Invoice), new("vendor", Vendor), new("amount", AmountType)],
        [
            new("ReadyForReview", [I]), new("Authorized", [V]),
            new("PaymentApproved", [I, V, Amount]), new("Unpaid", [I]),
            new("PaymentAmount", [I, Amount])
        ],
        [new("Paid", [I])], Cost: 1, Inputs: ["amount"]);

    public Condition Goal { get; } = new("ReadyForReview", [InvoiceId]);
    public EvidenceEvaluator Evaluator { get; }
    public Planner Planner { get; }
    public InvoiceReviewExecutor Executor { get; }

    public InvoiceFixture(bool missingReceipt, TimeProvider? clock = null,
        IEnumerable<Observation>? additionalEvidence = null, Observation? ledgerMatch = null,
        bool includeComposite = false, bool includeLedgerContract = true)
    {
        var composition = includeComposite ? new ReceiptReviewComposition(ReceiptComposite, VendorCheck, ReceiptRule) : null;
        CapabilityContract[] capabilities =
        [
            VendorCheck,
            new(LedgerId, 1, CapabilityKind.Compute, [new("invoice", Invoice), new("vendor", Vendor)],
                [new("InvoiceVendor", [I, V]), new("Authorized", [V]), new("LedgerMatched", [I])],
                [new("ReadyForReview", [I])], Cost: 3),
            PaymentContract
        ];
        var registry = new Registry(
            [new(Invoice), new(Vendor, [VendorId.Value]), new(AmountType)],
            [
                new("ReadyForReview", [new("invoice", Invoice)]),
                new("InvoiceVendor", [new("invoice", Invoice), new("vendor", Vendor)]),
                new("Authorized", [new("vendor", Vendor)]),
                new("ReceiptMatched", [new("invoice", Invoice)]),
                new("LedgerMatched", [new("invoice", Invoice)]),
                new("PaymentApproved", [new("invoice", Invoice), new("vendor", Vendor), new("amount", AmountType)]),
                new("Unpaid", [new("invoice", Invoice)]),
                new("PaymentAmount", [new("invoice", Invoice), new("amount", AmountType)]),
                new("Paid", [new("invoice", Invoice)])
            ],
            (composition is null ? capabilities : [.. capabilities, ReceiptComposite])
                .Where(contract => includeLedgerContract || contract.Id != LedgerId),
            [ReceiptRule]);

        var store = new EvidenceStore(registry);
        Add("invoice-link", new("InvoiceVendor", [InvoiceId, VendorId]));
        if (ledgerMatch is null)
            Add("ledger-match", new("LedgerMatched", [InvoiceId]));
        else
            store.Add(ledgerMatch);
        if (!missingReceipt)
            Add("receipt-match", new("ReceiptMatched", [InvoiceId]));
        Add("expired-authorization", new("Authorized", [VendorId]), PlanningTime.AddHours(-1), PlanningTime);
        foreach (var observation in additionalEvidence ?? [])
            store.Add(observation);

        Evaluator = new(registry, store, clock ?? new FixtureClock(PlanningTime));
        Planner = new(registry, Evaluator);
        Executor = new(registry, store, Evaluator, composition);

        void Add(string id, Condition condition, DateTimeOffset? observedAt = null, DateTimeOffset? expiresAt = null) =>
            store.Add(new(id, condition, Truth.Satisfied, "synthetic-invoice", "fixture snapshot",
                observedAt ?? PlanningTime, expiresAt, $"synthetic-invoice/{id}"));
    }

    public PlanCandidate FindReceiptPlan() => FindReviewPlan(ReceiptRuleId);

    public PlanCandidate FindReviewPlan(string producerId) => Planner.Find(Goal).Candidates.Single(candidate =>
        candidate.Nodes.Single(node => node.Id == candidate.RootId).ProducerId == producerId);
}

internal sealed class FixtureClock(DateTimeOffset instant) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = instant;
    public override DateTimeOffset GetUtcNow() => Now;
}
