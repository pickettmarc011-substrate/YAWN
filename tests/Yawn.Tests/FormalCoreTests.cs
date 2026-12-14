using Yawn.Core;
using static Yawn.Core.Truth;

namespace Yawn.Tests;

public sealed class FormalCoreTests
{
    private const string Vendor = "vendor";
    private static readonly Term A = Term.Constant(Vendor, "a");
    private static readonly Term B = Term.Constant(Vendor, "b");
    private static readonly Term X = Term.Variable(Vendor, "x");
    private static readonly Condition Authorized = new("Authorized", [A]);
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ConditionsHaveStructuralKeysIncludingTypeAndPolarity()
    {
        var copy = new Condition("Authorized", [Term.Constant(Vendor, "a")]);
        Assert.Equal(Authorized, copy);
        Assert.Equal(Authorized.GetHashCode(), copy.GetHashCode());
        Assert.Equal(Authorized.CanonicalKey(), copy.CanonicalKey());
        Assert.NotEqual(Authorized, copy.Negate());
        Assert.NotEqual(Authorized.CanonicalKey(), copy.Negate().CanonicalKey());
        Assert.NotEqual(Authorized.CanonicalKey(), new Condition("Authorized", [Term.Constant("invoice", "a")]).CanonicalKey());
    }

    [Fact]
    public void UnificationChecksConstantsRepeatedVariablesTypesAndPolarity()
    {
        var pattern = new Condition("Pair", [X, X, B]);
        Assert.Equal(A, Unification.Match(pattern, new Condition("Pair", [A, A, B]))!["x"]);
        Assert.Null(Unification.Match(pattern, new Condition("Pair", [A, B, B])));
        Assert.Null(Unification.Match(pattern, new Condition("Pair", [A, A, A])));
        Assert.Null(Unification.Match(pattern, new Condition("Pair", [A, A, B], true)));
        Assert.Null(Unification.Match(pattern, new Condition("Pair", [A, Term.Constant("invoice", "a"), B])));
        Assert.Throws<ArgumentException>(() => Unification.Match(pattern, pattern));
    }

    [Fact]
    public void RegistryRejectsInvalidGroundConditionsAndUnsafeContractsAndRules()
    {
        var registry = MakeRegistry();
        Assert.Throws<ArgumentException>(() => registry.ValidateGround(new("Typo", [A])));
        Assert.Throws<ArgumentException>(() => registry.ValidateGround(new("Authorized", [])));
        Assert.Throws<ArgumentException>(() => registry.ValidateGround(new("Authorized", [Term.Constant("wrong", "a")])));
        Assert.Throws<ArgumentException>(() => registry.ValidateGround(new("Authorized", [X])));

        var contract = new CapabilityContract("check", 1, CapabilityKind.Observe, [new("x", Vendor)],
            [new("Authorized", [X])], [Authorized]);
        Assert.Throws<ArgumentException>(() => MakeRegistry([contract]));
        Assert.Throws<ArgumentException>(() => MakeRegistry([contract with { Parameters = [] }]));
        Assert.Throws<ArgumentException>(() => MakeRegistry([contract with { Inputs = ["typo"] }]));
        Assert.Throws<ArgumentException>(() => MakeRegistry(rules:
            [new("unsafe", 1, [new("x", Vendor)], new Expression.Atom(new("Authorized", [X])), Authorized)]));
        Assert.Single(MakeRegistry([contract with { Inputs = ["x"] }]).Capabilities);
    }

    [Fact]
    public void ObservationsAreGroundAndHaveUniqueIds()
    {
        var store = new EvidenceStore(MakeRegistry());
        var observation = Observe("a", Authorized, Satisfied, Now);
        Assert.Throws<ArgumentException>(() => store.Add(observation with { GroundCondition = new("Authorized", [X]) }));
        Assert.Throws<ArgumentException>(() => store.Add(observation with { ExpiresAt = Now }));
        store.Add(observation);
        Assert.Throws<ArgumentException>(() => store.Add(observation));
        Assert.Single(store.Read(Authorized));
    }

    [Fact]
    public void FreshnessUsesAnInclusiveStartAndExclusiveExpiry()
    {
        var registry = MakeRegistry();
        var store = new EvidenceStore(registry);
        var clock = new ManualClock(Now.AddTicks(-1));
        var evaluator = new EvidenceEvaluator(registry, store, clock);
        Assert.Equal(EvidenceStatus.Missing, evaluator.Evaluate(Authorized).Status);
        var expiry = Now.AddMinutes(5);
        store.Add(Observe("window", Authorized, Satisfied, Now) with { ExpiresAt = expiry });
        Assert.Equal(EvidenceStatus.NotCurrent, evaluator.Evaluate(Authorized).Status);
        clock.Now = Now;
        Assert.Equal(Satisfied, evaluator.Evaluate(Authorized).Value);
        clock.Now = expiry.AddTicks(-1);
        Assert.Equal(Satisfied, evaluator.Evaluate(Authorized).Value);
        clock.Now = expiry;
        Assert.Equal(Unknown, evaluator.Evaluate(Authorized).Value);
        Assert.Equal(EvidenceStatus.NotCurrent, evaluator.Evaluate(Authorized).Status);
    }

    [Fact]
    public void ExplicitNegationConflictsUntilContradictoryEvidenceExpires()
    {
        var registry = MakeRegistry();
        var store = new EvidenceStore(registry);
        var clock = new ManualClock(Now);
        var evaluator = new EvidenceEvaluator(registry, store, clock);
        Assert.Equal(Unknown, evaluator.Evaluate(Authorized.Negate()).Value);
        store.Add(Observe("deny", Authorized.Negate(), Satisfied, Now));
        Assert.Equal(Satisfied, evaluator.Evaluate(Authorized.Negate()).Value);
        Assert.Equal(Unsatisfied, evaluator.Evaluate(Authorized).Value);

        clock.Now = Now.AddMinutes(1);
        store.Add(Observe("allow", Authorized, Satisfied, clock.Now) with { ExpiresAt = Now.AddMinutes(2) });
        store.Add(Observe("abstain", Authorized, Unknown, Now));
        var conflict = evaluator.Evaluate(Authorized);
        Assert.Equal(Unknown, conflict.Value);
        Assert.Equal(EvidenceStatus.Conflicting, conflict.Status);
        Assert.Equal(new[] { "abstain", "allow", "deny" }, conflict.CurrentObservationIds);
        Assert.Equal(Unknown, evaluator.Evaluate(Authorized.Negate()).Value);
        clock.Now = Now.AddMinutes(2);
        Assert.Equal(Unsatisfied, evaluator.Evaluate(Authorized).Value);
        Assert.Equal(3, store.Read(Authorized.Negate()).Count);
    }

    [Fact]
    public void CompoundEvaluationAppliesStrongKleeneLogic()
    {
        var registry = MakeRegistry();
        var store = new EvidenceStore(registry);
        var evaluator = new EvidenceEvaluator(registry, store, new ManualClock(Now));
        var allowed = new Expression.Atom(Authorized);
        var unknown = new Expression.Atom(new("Authorized", [B]));
        store.Add(Observe("allow", Authorized.Negate(), Unsatisfied, Now));
        store.Add(Observe("abstain", unknown.Condition, Unknown, Now));
        Assert.Equal(EvidenceStatus.Inconclusive, evaluator.Evaluate(unknown.Condition).Status);
        Assert.Equal(Unknown, evaluator.Evaluate(new Expression.Not(unknown)));
        Assert.Equal(Unknown, evaluator.Evaluate(new Expression.And(allowed, unknown)));
        Assert.Equal(Unsatisfied, evaluator.Evaluate(new Expression.And(new Expression.Not(allowed), unknown)));
        Assert.Equal(Satisfied, evaluator.Evaluate(new Expression.Or(allowed, unknown)));
        Assert.Equal(Unknown, evaluator.Evaluate(new Expression.Or(new Expression.Not(allowed), unknown)));
    }

    private static Registry MakeRegistry(CapabilityContract[]? capabilities = null, RuleDefinition[]? rules = null) =>
        new([new(Vendor)], [new("Authorized", [new("vendor", Vendor)])], capabilities ?? [], rules);

    private static Observation Observe(string id, Condition condition, Truth value, DateTimeOffset at) =>
        new(id, condition, value, "fixture", "test", at, null, $"fixture/{id}");

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
