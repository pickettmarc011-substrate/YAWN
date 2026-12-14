using Yawn.Core;

namespace Yawn.Demo;

internal sealed class InvoiceFixture
{
    private const string Invoice = "invoice";
    private const string Vendor = "vendor";
    private static readonly Term InvoiceId = Term.Constant(Invoice, "INV-1042");
    private static readonly Term VendorId = Term.Constant(Vendor, "V-7");
    private static readonly Term I = Term.Variable(Invoice, "invoice");
    private static readonly Term V = Term.Variable(Vendor, "vendor");
    private static readonly DateTimeOffset AsOf = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public Condition Goal { get; } = new("ReadyForReview", [InvoiceId]);
    public EvidenceEvaluator Evaluator { get; }
    public Planner Planner { get; }

    public InvoiceFixture(bool missingReceipt)
    {
        var registry = new Registry(
            [new(Invoice), new(Vendor, [VendorId.Value])],
            [
                new("ReadyForReview", [new("invoice", Invoice)]),
                new("InvoiceVendor", [new("invoice", Invoice), new("vendor", Vendor)]),
                new("Authorized", [new("vendor", Vendor)]),
                new("ReceiptMatched", [new("invoice", Invoice)]),
                new("LedgerMatched", [new("invoice", Invoice)])
            ],
            [
                new("check-vendor-register", 1, CapabilityKind.Observe, [new("vendor", Vendor)], [],
                    [new("Authorized", [V])], Cost: 1),
                new("compare-ledger", 1, CapabilityKind.Compute, [new("invoice", Invoice), new("vendor", Vendor)],
                    [new("InvoiceVendor", [I, V]), new("Authorized", [V]), new("LedgerMatched", [I])],
                    [new("ReadyForReview", [I])], Cost: 3)
            ],
            [
                new("receipt-review", 1, [new("invoice", Invoice), new("vendor", Vendor)],
                    new Expression.And(new Expression.Atom(new("InvoiceVendor", [I, V])),
                        new Expression.And(new Expression.Atom(new("Authorized", [V])),
                            new Expression.Atom(new("ReceiptMatched", [I])))),
                    new("ReadyForReview", [I]))
            ]);

        var store = new EvidenceStore(registry);
        Add("invoice-link", new("InvoiceVendor", [InvoiceId, VendorId]));
        Add("ledger-match", new("LedgerMatched", [InvoiceId]));
        if (!missingReceipt)
            Add("receipt-match", new("ReceiptMatched", [InvoiceId]));
        Add("expired-authorization", new("Authorized", [VendorId]), AsOf.AddHours(-1), AsOf);

        Evaluator = new(registry, store, new FixtureClock());
        Planner = new(registry, Evaluator);

        void Add(string id, Condition condition, DateTimeOffset? observedAt = null, DateTimeOffset? expiresAt = null) =>
            store.Add(new(id, condition, Truth.Satisfied, "synthetic-invoice", "fixture snapshot",
                observedAt ?? AsOf, expiresAt, $"synthetic-invoice/{id}"));
    }

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => AsOf;
    }
}
