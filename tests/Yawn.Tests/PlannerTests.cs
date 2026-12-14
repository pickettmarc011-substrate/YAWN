using Yawn.Core;

namespace Yawn.Tests;

public sealed class PlannerTests
{
    private const string Item = "item";
    private const string Vendor = "vendor";
    private static readonly Term A = Term.Constant(Item, "a");
    private static readonly Term B = Term.Constant(Item, "b");
    private static readonly Term X = Term.Variable(Item, "x");
    private static readonly Term V = Term.Variable(Vendor, "v");
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AlternativesHaveStableOrderAndPlanningDoesNotEstablishEffects()
    {
        var goal = C("Goal", A);
        var caps = new[]
        {
            Cap("z-compute", C("Goal", X), cost: 2),
            Cap("b-action", C("Goal", X), kind: CapabilityKind.Act),
            Cap("a-observe", C("Goal", X), kind: CapabilityKind.Observe)
        };
        var (planner, _, evaluator) = Setup(caps);
        var result = planner.Find(goal);
        var (reordered, _, _) = Setup(caps.Reverse().ToArray());
        Assert.Equal(new[] { "a-observe", "b-action", "z-compute" }, ProducerOrder(result));
        Assert.Equal(ProducerOrder(result), ProducerOrder(reordered.Find(goal)));
        Assert.Equal(new long[] { 1, 1, 2 }, result.Candidates.Select(item => item.Cost));
        Assert.All(result.Candidates, plan =>
        {
            Assert.True(plan.StructurallyResolved);
            Assert.Equal(A, plan.Nodes.Single().Bindings["x"]);
            Assert.Equal(3, plan.Nodes.Single().ProducerVersion);
        });
        Assert.Equal(CapabilityKind.Observe, result.Candidates[0].Nodes.Single().CapabilityKind);
        Assert.Equal(CapabilityKind.Act, result.Candidates[1].Nodes.Single().CapabilityKind);
        Assert.Equal(Truth.Unknown, result.GoalEvidence.Value);
        Assert.Equal(Truth.Unknown, evaluator.Evaluate(goal).Value);
    }

    [Fact]
    public void IndexedPolarityAndCurrentEvidenceRemainDistinct()
    {
        var goal = C("Goal", A).Negate();
        var (planner, store, _) = Setup([Cap("positive", C("Goal", X)), Cap("negative", C("Goal", X).Negate())]);
        Assert.Equal("negative", Assert.Single(ProducerOrder(planner.Find(goal))));

        store.Add(Observe("initial", goal.Negate(), Truth.Satisfied));
        Assert.Equal(Truth.Unsatisfied, planner.Find(goal).GoalEvidence.Value);
        store.Add(Observe("present", goal, Truth.Satisfied) with { ObservedAt = Now.AddMinutes(1) });
        Assert.Equal(Truth.Satisfied, planner.Find(goal.Negate()).GoalEvidence.Value);
        Assert.Equal(PlanNodeKind.Evidence, Assert.Single(Assert.Single(planner.Find(goal.Negate()).Candidates).Nodes).Kind);
    }

    [Fact]
    public void ReportsUnresolvedRequirementsAndPreservesSharedDependencies()
    {
        var (planner, _, _) = Setup(
        [
            Cap("finish", C("Goal", X), [C("Left", X), C("Right", X)]),
            Cap("left", C("Left", X), [C("Shared", X)]),
            Cap("right", C("Right", X), [C("Shared", X), C("Missing", X)]),
            Cap("observe", C("Shared", X), kind: CapabilityKind.Observe, cost: 5)
        ]);
        var plan = Assert.Single(planner.Find(C("Goal", A)).Candidates);
        var shared = Assert.Single(plan.Nodes.Where(node => node.ProducerId == "observe"));
        Assert.Equal(2, plan.Nodes.Count(node => node.Dependencies.Contains(shared.Id)));
        Assert.Equal(8, plan.Cost);
        Assert.False(plan.StructurallyResolved);
        Assert.Equal(C("Missing", A), Assert.Single(plan.Unresolved).Condition);
        Assert.All(plan.Nodes, node => Assert.All(node.Dependencies, id => Assert.True(id < node.Id)));
    }

    [Fact]
    public void CycleDoesNotEliminateAlternativeOrDifferentGroundBinding()
    {
        var (planner, _, _) = Setup(
        [
            Cap("cycle", C("Goal", X), [C("Left", X)]),
            Cap("back", C("Left", X), [C("Goal", X)]),
            Cap("different-item", C("Goal", A), [C("Goal", B)]),
            Cap("base", C("Goal", B))
        ]);
        var result = planner.Find(C("Goal", A));
        Assert.Empty(result.LimitsReached);
        var valid = Assert.Single(result.Candidates.Where(plan => plan.StructurallyResolved));
        Assert.Contains(valid.Nodes, node => node.ProducerId == "base" && node.Condition.Equals(C("Goal", B)));
        Assert.Contains(result.Candidates.SelectMany(plan => plan.Unresolved),
            node => node.Explanation.Contains("Cycle", StringComparison.Ordinal));
    }

    [Fact]
    public void BindsNonEffectVariablesFromOrdinalDomainsOrDeclaredInputs()
    {
        var cap = new CapabilityContract("review", 1, CapabilityKind.Compute,
            [new("x", Item), new("v", Vendor)], [C("VendorOk", V)], [C("Goal", X)], Inputs: ["v"]);
        var (planner, _, _) = Setup([cap], domain: ["z", "a", "z"]);
        var goal = C("Goal", A);
        Assert.Equal(new[] { "a", "z" }, planner.Find(goal).Candidates
            .Select(candidate => candidate.Nodes[^1].Bindings["v"].Value));
        var supplied = Term.Constant(Vendor, "outside");
        var limited = Assert.Single(planner.Find(goal, inputs: [new("review", "v", supplied)]).Candidates);
        Assert.Equal(supplied, limited.Nodes[^1].Bindings["v"]);
        Assert.Throws<ArgumentException>(() => planner.Find(goal, inputs: [new("review", "v", A)]));
        Assert.Throws<ArgumentException>(() => planner.Find(goal, inputs: [new("review", "x", A)]));

        var (inputOnly, _, _) = Setup([cap]);
        Assert.Equal(goal, Assert.Single(Assert.Single(inputOnly.Find(goal).Candidates).Unresolved).Condition);
        Assert.Equal(supplied, Assert.Single(inputOnly.Find(goal, inputs: [new("review", "v", supplied)])
            .Candidates).Nodes[^1].Bindings["v"]);
    }

    [Fact]
    public void CompoundRulesPreserveDisjunctionAndRequireEvidenceForNegatedAtoms()
    {
        var left = new Expression.Atom(C("Left", X));
        var right = new Expression.Atom(C("Right", X));
        var rule = new RuleDefinition("policy", 2, [new("x", Item)],
            new Expression.Not(new Expression.And(left, right)), C("Goal", X));
        var (planner, store, evaluator) = Setup([], [rule]);
        var goal = C("Goal", A);
        var unknown = planner.Find(goal);
        Assert.Equal(2, unknown.Candidates.Length);
        Assert.All(unknown.Candidates, plan => Assert.True(Assert.Single(plan.Unresolved).Condition.Negated));
        store.Add(Observe("deny-right", C("Right", A), Truth.Unsatisfied));
        var result = planner.Find(goal);
        var solved = Assert.Single(result.Candidates.Where(plan => plan.StructurallyResolved));
        Assert.Equal(2, solved.Nodes.Length);
        Assert.Equal(C("Right", A).Negate(), solved.Nodes[0].Condition);
        Assert.Equal(PlanNodeKind.Evidence, solved.Nodes[0].Kind);
        Assert.Equal(PlanNodeKind.Rule, solved.Nodes[^1].Kind);
        Assert.Equal(2, solved.Nodes[^1].ProducerVersion);
        Assert.Equal(Truth.Unknown, evaluator.Evaluate(goal).Value);
    }

    [Fact]
    public void ReportsDepthCandidateAndExpansionLimitsIndependently()
    {
        var (planner, _, _) = Setup(
        [
            Cap("direct", C("Goal", X)),
            Cap("via-left", C("Goal", X), [C("Left", X)]),
            Cap("left", C("Left", X))
        ]);
        var goal = C("Goal", A);
        var shallow = planner.Find(goal, new(MaxDepth: 1));
        Assert.Equal(SearchLimit.Depth, Assert.Single(shallow.LimitsReached));
        Assert.Equal(C("Left", A), Assert.Single(shallow.Candidates.SelectMany(plan => plan.Unresolved)).Condition);
        var capped = planner.Find(goal, new(MaxCandidates: 1));
        Assert.Equal(SearchLimit.Candidates, Assert.Single(capped.LimitsReached));
        Assert.Single(capped.Candidates);
        var exhausted = planner.Find(goal, new(MaxExpansions: 1));
        Assert.Equal(SearchLimit.Expansions, Assert.Single(exhausted.LimitsReached));
        Assert.Equal(1, exhausted.Expansions);
        Assert.Empty(exhausted.Candidates);
        Assert.Empty(planner.Find(goal, new(MaxCandidates: 2)).LimitsReached);
    }

    private static IEnumerable<string?> ProducerOrder(PlanningResult result) =>
        result.Candidates.Select(plan => plan.Nodes[^1].ProducerId);

    private static Condition C(string name, Term item) => new(name, [item]);

    private static CapabilityContract Cap(string id, Condition effect, Condition[]? needs = null,
        CapabilityKind kind = CapabilityKind.Compute, int cost = 1)
    {
        var requirements = needs ?? [];
        var parameters = requirements.Append(effect).SelectMany(condition => condition.Arguments)
            .Where(term => term.IsVariable).Distinct().Select(term => new Parameter(term.Value, term.Type));
        return new(id, 3, kind, [.. parameters], [.. requirements], [effect], cost);
    }

    private static (Planner Planner, EvidenceStore Store, EvidenceEvaluator Evaluator) Setup(
        CapabilityContract[] capabilities, RuleDefinition[]? rules = null, string[]? domain = null)
    {
        var registry = new Registry([new(Item), new(Vendor, [.. domain ?? []])],
            [.. new[] { "Goal", "Left", "Right", "Shared", "Missing" }
                .Select(name => new PredicateDefinition(name, [new("item", Item)])),
                new("VendorOk", [new("vendor", Vendor)])], capabilities, rules);
        var store = new EvidenceStore(registry);
        var evaluator = new EvidenceEvaluator(registry, store, new FixedClock());
        return (new(registry, evaluator), store, evaluator);
    }

    private static Observation Observe(string id, Condition condition, Truth value) =>
        new(id, condition, value, "fixture", "test", Now, null, $"fixture/{id}");

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
