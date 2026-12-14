using System.Collections.Immutable;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record ReviewCheck(int NodeId, Condition Condition, Evaluation Evidence);

internal sealed record ReviewResult(
    PlanNode Producer, DateTimeOffset CheckedAt, Observation? VendorObservation,
    ImmutableArray<ReviewCheck> Prerequisites, Truth Requirements, Evaluation GoalEvidence,
    ReviewExpansion? Expansion = null)
{
    public bool Verified => Requirements == Truth.Satisfied && GoalEvidence.Value != Truth.Unsatisfied &&
        GoalEvidence.Status != EvidenceStatus.Conflicting;

    public int? InvalidatedNodeId => Verified ? null : Producer.Id;
}

internal sealed class InvoiceReviewExecutor(Registry registry, EvidenceStore store, EvidenceEvaluator evaluator,
    ReceiptReviewComposition? composition = null)
{
    private int observationSequence;

    public ReviewResult Execute(PlanCandidate candidate, Func<Term, Truth> readVendor)
    {
        var expansion = ExpandIfComposite(candidate);
        var (root, requirements, dependencies) = ReadReviewPlan(expansion?.Plan ?? candidate);
        var check = dependencies.SingleOrDefault(node => node.Kind == PlanNodeKind.Capability);
        Observation? observation = null;
        if (check is not null)
        {
            var contract = registry.Capabilities.Single(item => item.Id == InvoiceFixture.VendorCheckId);
            var vendor = root.Bindings["vendor"];
            var authorization = new Condition("Authorized", [vendor]);
            if (check.ProducerId != contract.Id || check.ProducerVersion != contract.Version ||
                check.CapabilityKind != CapabilityKind.Observe || check.Bindings["vendor"] != vendor ||
                !check.Condition.Equals(authorization) || !check.Dependencies.IsEmpty ||
                !contract.Requires.IsEmpty || !contract.PossibleEffects.Any(effect =>
                    effect.Bind(check.Bindings).Equals(authorization)))
                throw new ArgumentException("Expected the active vendor-register observation.", nameof(candidate));
            registry.ValidateGround(authorization);

            var beforeRead = evaluator.GetUtcNow();
            if (evaluator.Evaluate(authorization, beforeRead).Value == Truth.Unknown &&
                dependencies.Where(node => node.Id != check.Id)
                    .All(node => evaluator.Evaluate(node.Condition, beforeRead).Value == Truth.Satisfied))
            {
                var status = readVendor(vendor);
                var observedAt = evaluator.GetUtcNow();
                observation = new($"vendor-register-{++observationSequence}", authorization, status,
                    "synthetic-vendor-register", "fixture observation", observedAt, observedAt.AddMinutes(5),
                    $"synthetic-vendor-register/{vendor.Value}");
                store.Add(observation);
            }
        }

        return Verify(root, requirements, dependencies.Select(node => (node.Id, node.Condition)), observation)
            with { Expansion = expansion };
    }

    // Derived conclusions are checked against current evidence instead of being stored as observations.
    public ReviewResult Verify(PlanCandidate candidate)
    {
        var expansion = ExpandIfComposite(candidate);
        var (root, requirements, dependencies) = ReadReviewPlan(expansion?.Plan ?? candidate);
        return Verify(root, requirements, dependencies.Select(node => (node.Id, node.Condition)), null)
            with { Expansion = expansion };
    }

    // A direct tool invocation binds an authorized review producer without discovering a plan.
    public ReviewResult VerifyDirect(ImmutableSortedDictionary<string, Term> inputs, ReviewRoute route)
    {
        if (route == ReviewRoute.Receipt)
        {
            var rule = registry.Rules.Single(item => item.Id == InvoiceFixture.ReceiptRuleId);
            var bindings = BindInputs(rule.Parameters);
            return VerifyBound(rule.Id, rule.Version, null, rule.Conclusion.Bind(bindings), Bind(rule.Premise, bindings), bindings);
        }
        if (route == ReviewRoute.Ledger)
        {
            var contract = registry.Capabilities.Single(item => item.Id == InvoiceFixture.LedgerId);
            var bindings = BindInputs(contract.Parameters);
            return VerifyBound(contract.Id, contract.Version, contract.Kind, contract.PossibleEffects.Single().Bind(bindings),
                BindRequirements(contract, bindings), bindings);
        }
        throw new ArgumentOutOfRangeException(nameof(route));

        ImmutableSortedDictionary<string, Term> BindInputs(ImmutableArray<Parameter> parameters) =>
            parameters.ToImmutableSortedDictionary(parameter => parameter.Name,
            parameter => inputs[parameter.Name], StringComparer.Ordinal);
    }

    private ReviewResult VerifyBound(string id, int version, CapabilityKind? capabilityKind, Condition conclusion,
        Expression requirements, ImmutableSortedDictionary<string, Term> bindings)
    {
        var checks = Conjuncts(requirements).Select((condition, index) => (Id: index + 1, Condition: condition)).ToArray();
        var kind = capabilityKind is null ? PlanNodeKind.Rule : PlanNodeKind.Capability;
        var root = new PlanNode(checks.Length + 1, conclusion, kind, evaluator.Evaluate(conclusion),
            "Verify the chosen review route at the payment boundary.", [.. checks.Select(check => check.Id)],
            0, id, version, capabilityKind, bindings);
        return Verify(root, requirements, checks, null);
    }

    private ReviewExpansion? ExpandIfComposite(PlanCandidate candidate)
    {
        var root = candidate.Nodes.Single(node => node.Id == candidate.RootId);
        return root.CapabilityKind == CapabilityKind.Composite
            ? (composition ?? throw new ArgumentException("No receipt composite is registered.", nameof(candidate)))
                .Expand(candidate, root, evaluator)
            : null;
    }

    private ReviewResult Verify(PlanNode root, Expression requirements,
        IEnumerable<(int Id, Condition Condition)> dependencies, Observation? observation)
    {
        var now = evaluator.GetUtcNow();
        return new(root, now, observation,
            [.. dependencies.Select(node => new ReviewCheck(node.Id, node.Condition, evaluator.Evaluate(node.Condition, now)))],
            evaluator.Evaluate(requirements, now), evaluator.Evaluate(root.Condition, now));
    }

    private (PlanNode Root, Expression Requirements, ImmutableArray<PlanNode> Dependencies) ReadReviewPlan(
        PlanCandidate candidate)
    {
        var root = candidate.Nodes.Single(node => node.Id == candidate.RootId);
        ImmutableArray<PlanNode> dependencies = [.. root.Dependencies.Select(id =>
            candidate.Nodes.Single(node => node.Id == id))];
        if (root.ProducerId == InvoiceFixture.ReceiptRuleId)
        {
            var rule = registry.Rules.Single(item => item.Id == InvoiceFixture.ReceiptRuleId);
            if (root.Kind == PlanNodeKind.Rule && root.ProducerVersion == rule.Version &&
                rule.Conclusion.Bind(root.Bindings).Equals(root.Condition))
                return (root, Bind(rule.Premise, root.Bindings), dependencies);
        }
        if (root.ProducerId == InvoiceFixture.LedgerId)
        {
            var contract = registry.Capabilities.Single(item => item.Id == InvoiceFixture.LedgerId);
            if (root.Kind == PlanNodeKind.Capability && root.CapabilityKind == CapabilityKind.Compute &&
                root.ProducerVersion == contract.Version &&
                contract.PossibleEffects.Any(effect => effect.Bind(root.Bindings).Equals(root.Condition)))
                return (root, BindRequirements(contract, root.Bindings), dependencies);
        }
        throw new ArgumentException("Expected a candidate for an active invoice-review producer.", nameof(candidate));
    }

    private static Expression BindRequirements(CapabilityContract contract, ImmutableSortedDictionary<string, Term> bindings) =>
        contract.Requires.Select(condition => (Expression)new Expression.Atom(condition.Bind(bindings)))
            .Aggregate((left, right) => new Expression.And(left, right));

    private static Expression Bind(Expression expression, ImmutableSortedDictionary<string, Term> bindings) =>
        expression switch
        {
            Expression.Atom atom => new Expression.Atom(atom.Condition.Bind(bindings)),
            Expression.And and => new Expression.And(Bind(and.Left, bindings), Bind(and.Right, bindings)),
            _ => throw new InvalidOperationException("Receipt review requires a conjunction of conditions.")
        };

    internal static IEnumerable<Condition> Conjuncts(Expression expression) => expression switch
    {
        Expression.Atom atom => [atom.Condition],
        Expression.And and => Conjuncts(and.Left).Concat(Conjuncts(and.Right)),
        _ => throw new ArgumentException("Receipt review requires a conjunction.", nameof(expression))
    };
}
