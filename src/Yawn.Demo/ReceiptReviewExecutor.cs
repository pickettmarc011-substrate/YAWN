using System.Collections.Immutable;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record ReviewCheck(int NodeId, Condition Condition, Evaluation Evidence);

internal sealed record ReviewResult(
    PlanNode Rule, DateTimeOffset CheckedAt, Observation? VendorObservation,
    ImmutableArray<ReviewCheck> Prerequisites, Truth Premise, Evaluation GoalEvidence)
{
    public bool Verified => Premise == Truth.Satisfied && GoalEvidence.Value != Truth.Unsatisfied &&
        GoalEvidence.Status != EvidenceStatus.Conflicting;

    public int? InvalidatedNodeId => Verified ? null : Rule.Id;
}

internal sealed class ReceiptReviewExecutor(Registry registry, EvidenceStore store, EvidenceEvaluator evaluator)
{
    private int observationSequence;

    public ReviewResult Execute(PlanCandidate candidate, Func<Term, Truth> readVendor)
    {
        var (root, rule, dependencies) = ReadReceiptPlan(candidate);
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

            var status = readVendor(vendor);
            var observedAt = evaluator.GetUtcNow();
            observation = new($"vendor-register-{++observationSequence}", authorization, status,
                "synthetic-vendor-register", "fixture observation", observedAt, observedAt.AddMinutes(5),
                $"synthetic-vendor-register/{vendor.Value}");
            store.Add(observation);
        }

        return Verify(root, rule, dependencies, observation);
    }

    // Derived conclusions are checked against current evidence instead of being stored as observations.
    public ReviewResult Verify(PlanCandidate candidate)
    {
        var (root, rule, dependencies) = ReadReceiptPlan(candidate);
        return Verify(root, rule, dependencies, null);
    }

    private ReviewResult Verify(PlanNode root, RuleDefinition rule,
        ImmutableArray<PlanNode> dependencies, Observation? observation)
    {
        var now = evaluator.GetUtcNow();
        return new(root, now, observation,
            [.. dependencies.Select(node => new ReviewCheck(node.Id, node.Condition, evaluator.Evaluate(node.Condition, now)))],
            evaluator.Evaluate(Bind(rule.Premise, root.Bindings), now), evaluator.Evaluate(root.Condition, now));
    }

    private (PlanNode Root, RuleDefinition Rule, ImmutableArray<PlanNode> Dependencies) ReadReceiptPlan(
        PlanCandidate candidate)
    {
        var root = candidate.Nodes.Single(node => node.Id == candidate.RootId);
        var rule = registry.Rules.Single(item => item.Id == InvoiceFixture.ReceiptRuleId);
        if (root.Kind != PlanNodeKind.Rule || root.ProducerId != rule.Id || root.ProducerVersion != rule.Version ||
            !rule.Conclusion.Bind(root.Bindings).Equals(root.Condition))
            throw new ArgumentException("Expected a candidate for the active receipt-review rule.", nameof(candidate));

        ImmutableArray<PlanNode> dependencies = [.. root.Dependencies.Select(id =>
            candidate.Nodes.Single(node => node.Id == id))];
        return (root, rule, dependencies);
    }

    private static Expression Bind(Expression expression, ImmutableSortedDictionary<string, Term> bindings) =>
        expression switch
        {
            Expression.Atom atom => new Expression.Atom(atom.Condition.Bind(bindings)),
            Expression.And and => new Expression.And(Bind(and.Left, bindings), Bind(and.Right, bindings)),
            _ => throw new InvalidOperationException("Receipt review requires a conjunction of conditions.")
        };
}
