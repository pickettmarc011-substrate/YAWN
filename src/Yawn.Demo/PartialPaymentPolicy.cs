using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Yawn.Core;
using static Yawn.Demo.InvoiceFixture;

namespace Yawn.Demo;

internal sealed record PartialPaymentPolicy(string Id, int Version, string Text, bool PermitsPartialPayment,
    bool RequiresCorroboration = false)
{
    internal const string PermitClause = "Permit a partial payment for the confirmed received quantity.";
    internal const string CorroborationClause = "Require an independent warehouse count corroborating the received quantity.";

    public string Reference => $"{Id}@{Version}";
    public string EvidenceId => $"synthetic-policy/{Reference}";
    public string Digest => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));

    public static PartialPaymentPolicy Initial { get; } = new("partial-receipt-policy", 1,
        PermitClause + " Require a linked, authorized vendor and a confirmed quantity strictly between zero and the order quantity.",
        true);

    public static PartialPaymentPolicy Replacement { get; } = new("partial-receipt-policy", 2,
        "Require complete receipt. Route partial receipts to review.", false);

    public static PartialPaymentPolicy Corroborated { get; } = new(Initial.Id, 3,
        Initial.Text + " " + CorroborationClause, true, RequiresCorroboration: true);
}

internal sealed record PartialInvoice(string Id, string VendorId, int OrderedUnits, int ReceivedUnits, long UnitCents,
    bool VendorLinked = true, Truth Authorization = Truth.Satisfied, Truth ReceiptConfirmed = Truth.Satisfied,
    bool PolicyApplies = true, bool ExpiredReceipt = false, bool ConflictingReceipt = false,
    Truth WarehouseCorroboration = Truth.Satisfied);

internal sealed record PartialSnapshot(PartialInvoice Invoice, PartialPaymentPolicy Policy, DateTimeOffset AsOf,
    Condition Goal, ImmutableArray<Observation> Observations);

internal sealed record EligibilityResult(Truth Eligibility, Truth? Premise, long? QuoteCents,
    string? RuleId, int? RuleVersion, ImmutableArray<string> EvidenceIds);

internal static class PartialPaymentDomain
{
    internal const string Eligible = "PartialPaymentEligible";
    internal const string Linked = "InvoiceVendor";
    internal const string Confirmed = "ConfirmedPartialReceipt";
    internal const string Authorized = "Authorized";
    internal const string Allowed = "PartialPaymentPolicyApplies";
    internal const string Corroborated = "WarehouseCountCorroborates";
    private const string Quantity = "units";
    private const string PolicyVersion = "policy-version";
    private static readonly Parameter InvoiceParameter = new("invoice", Invoice);
    private static readonly Parameter VendorParameter = new("vendor", Vendor);
    private static readonly Parameter QuantityParameter = new("quantity", Quantity);
    private static readonly Term I = Term.Variable(Invoice, "invoice");
    private static readonly Term V = Term.Variable(Vendor, "vendor");
    private static readonly Term Q = Term.Variable(Quantity, "quantity");

    public static PartialSnapshot Inspect(PartialInvoice invoice, PartialPaymentPolicy policy, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(invoice.OrderedUnits);
        ArgumentOutOfRangeException.ThrowIfNegative(invoice.ReceivedUnits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(invoice.UnitCents);
        var i = Term.Constant(Invoice, invoice.Id);
        var v = Term.Constant(Vendor, invoice.VendorId);
        var q = Term.Constant(Quantity, invoice.ReceivedUnits.ToString(CultureInfo.InvariantCulture));
        var scope = Term.Constant(PolicyVersion, policy.Reference);
        var receipt = invoice.ReceivedUnits > 0 && invoice.ReceivedUnits < invoice.OrderedUnits
            ? invoice.ReceiptConfirmed : Truth.Unsatisfied;
        var receiptCondition = new Condition(Confirmed, [i, q]);
        var claims = ImmutableArray.CreateBuilder<Observation>();
        claims.Add(Fixture("vendor-link", new(Linked, [i, v]), invoice.VendorLinked ? Truth.Satisfied : Truth.Unsatisfied));
        claims.Add(Fixture("vendor-register", new(Authorized, [v]), invoice.Authorization));
        claims.Add(Fixture("receipt", receiptCondition, receipt,
            invoice.ExpiredReceipt ? now.AddMinutes(-5) : now));
        claims.Add(Fixture("warehouse-count", new(Corroborated, [i, q]), invoice.WarehouseCorroboration));
        if (invoice.ConflictingReceipt)
            claims.Add(Fixture("receipt-counterclaim", receiptCondition, Kleene.Not(receipt)));
        claims.Add(new(policy.EvidenceId, new(Allowed, [i, scope]),
            policy.PermitsPartialPayment && invoice.PolicyApplies ? Truth.Satisfied : Truth.Unsatisfied,
            "synthetic-policy", "active policy lookup", now, null, $"{policy.EvidenceId}/{policy.Digest}"));
        return new(invoice, policy, now, new(Eligible, [i, v, q]), claims.ToImmutable());

        Observation Fixture(string source, Condition condition, Truth value, DateTimeOffset? readAt = null) =>
            new($"{invoice.Id}/{source}", condition, value, $"synthetic-{source}", "fixture observation",
                readAt ?? now, (readAt ?? now).AddMinutes(5), $"synthetic-invoices/{invoice.Id}/{source}");
    }

    public static RuleDefinition Compile(PartialRuleProposal proposal)
    {
        if (proposal.Conclusion != Eligible || proposal.Requires.IsDefaultOrEmpty ||
            proposal.Requires.Distinct(StringComparer.Ordinal).Count() != proposal.Requires.Length)
            throw new ArgumentException("The proposal must have a known eligibility conclusion and distinct prerequisites.");
        var scope = Term.Constant(PolicyVersion, proposal.PolicyReference);
        var premise = proposal.Requires.Select(name => (Expression)new Expression.Atom(name switch
        {
            Linked => new(Linked, [I, V]),
            Confirmed => new(Confirmed, [I, Q]),
            Authorized => new(Authorized, [V]),
            Allowed => new(Allowed, [I, scope]),
            Corroborated => new(Corroborated, [I, Q]),
            _ => throw new ArgumentException($"Unknown rule prerequisite '{name}'.")
        })).Aggregate((left, right) => new Expression.And(left, right));
        var rule = new RuleDefinition(proposal.Id, proposal.Version, [InvoiceParameter, VendorParameter, QuantityParameter],
            premise, new(Eligible, [I, V, Q]));
        _ = RegistryFor(rule);
        return rule;
    }

    public static EligibilityResult Plan(PartialSnapshot snapshot, RuleDefinition? published)
    {
        var (registry, evaluator) = EvaluatorFor(snapshot, published);
        var result = new Planner(registry, evaluator).Find(snapshot.Goal);
        if (published is null || Unification.Match(published.Conclusion, snapshot.Goal) is not { } bindings)
            return new(Truth.Unknown, null, null, null, null, []);

        var premise = evaluator.Evaluate(published.Premise.Bind(bindings), snapshot.AsOf);
        var supported = premise == Truth.Satisfied && result.Candidates.Any(candidate => candidate.StructurallyResolved &&
            candidate.Nodes.Any(node => node.ProducerId == published.Id && node.ProducerVersion == published.Version));
        return Outcome(snapshot, premise, supported, published.Id, published.Version);
    }

    public static EligibilityResult EvaluatePolicy(PartialSnapshot snapshot, bool permitsPartial,
        bool requiresCorroboration = false)
    {
        var (_, evaluator) = EvaluatorFor(snapshot, null);
        var premise = snapshot.Observations.Select(item => item.GroundCondition).Distinct()
            .Where(condition => requiresCorroboration || condition.Predicate != Corroborated)
            .Select(condition => evaluator.Evaluate(condition, snapshot.AsOf).Value)
            .Aggregate(permitsPartial ? Truth.Satisfied : Truth.Unsatisfied, Kleene.And);
        return Outcome(snapshot, premise, premise == Truth.Satisfied, null, null);
    }

    private static EligibilityResult Outcome(PartialSnapshot snapshot, Truth premise, bool supported,
        string? producer, int? version) => new(supported ? Truth.Satisfied : Truth.Unknown, premise,
        supported ? checked(snapshot.Invoice.ReceivedUnits * snapshot.Invoice.UnitCents) : null,
        producer, version, [.. snapshot.Observations.Select(item => item.Id)]);

    private static (Registry Registry, EvidenceEvaluator Evaluator) EvaluatorFor(PartialSnapshot snapshot, RuleDefinition? published)
    {
        var registry = RegistryFor(published);
        var store = new EvidenceStore(registry);
        foreach (var observation in snapshot.Observations)
            store.Add(observation);
        return (registry, new(registry, store, new FixtureClock(snapshot.AsOf)));
    }

    private static Registry RegistryFor(RuleDefinition? published) => new(
        [new(Invoice), new(Vendor), new(Quantity), new(PolicyVersion)],
        [
            new(Linked, [InvoiceParameter, VendorParameter]),
            new(Authorized, [VendorParameter]),
            new(Confirmed, [InvoiceParameter, QuantityParameter]),
            new(Corroborated, [InvoiceParameter, QuantityParameter]),
            new(Allowed, [InvoiceParameter, new("policy", PolicyVersion)]),
            new(Eligible, [InvoiceParameter, VendorParameter, QuantityParameter])
        ],
        [], published is null ? [] : [published]);
}
