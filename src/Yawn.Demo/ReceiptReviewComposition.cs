using System.Collections.Immutable;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record ReviewExpansion(PlanNode Composite, PlanNode Observer, PlanCandidate Plan);

// The demo supports one fixed composition: a primitive observation followed by a pure rule.
internal sealed class ReceiptReviewComposition
{
    private readonly CapabilityContract contract;
    private readonly CapabilityContract observer;
    private readonly RuleDefinition rule;

    public ReceiptReviewComposition(CapabilityContract contract, CapabilityContract observer, RuleDefinition rule)
    {
        if (contract.Kind != CapabilityKind.Composite || observer.Kind != CapabilityKind.Observe || observer.Id == contract.Id)
            throw new ArgumentException("Receipt review can contain only a primitive observation and a rule.");
        if (!contract.Parameters.SequenceEqual(rule.Parameters) ||
            observer.Parameters.Any(parameter => !contract.Parameters.Contains(parameter)))
            throw new ArgumentException("The child bindings must match the composite parameters.");
        if (!observer.Requires.IsEmpty || observer.PossibleEffects.Length != 1 ||
            !contract.PossibleEffects.SequenceEqual([rule.Conclusion]))
            throw new ArgumentException("The composite must use an independent observation and expose only the rule conclusion.");

        var external = Atoms(rule.Premise).ToHashSet();
        if (!external.Remove(observer.PossibleEffects[0]) || !external.SetEquals(contract.Requires) ||
            external.Count != contract.Requires.Length)
            throw new ArgumentException("The composite must expose every rule prerequisite outside the child observation.");

        this.contract = contract;
        this.observer = observer;
        this.rule = rule;
    }

    public ReviewExpansion Expand(PlanCandidate candidate, PlanNode root, EvidenceEvaluator evaluator)
    {
        if (root.ProducerId != contract.Id || root.ProducerVersion != contract.Version ||
            root.Kind != PlanNodeKind.Capability || root.CapabilityKind != contract.Kind ||
            !contract.PossibleEffects[0].Bind(root.Bindings).Equals(root.Condition))
            throw new ArgumentException("Expected a candidate for the active receipt composite.", nameof(candidate));

        var external = root.Dependencies.Select(id => candidate.Nodes.Single(node => node.Id == id)).ToArray();
        var expected = contract.Requires.Select(requirement => requirement.Bind(root.Bindings)).ToHashSet();
        if (external.Length != expected.Count || !expected.SetEquals(external.Select(node => node.Condition)))
            throw new ArgumentException("The plan does not contain the composite's external prerequisites.", nameof(candidate));

        var asOf = evaluator.GetUtcNow();
        var nextId = candidate.Nodes.Max(node => node.Id) + 1;
        var observed = observer.PossibleEffects[0].Bind(root.Bindings);
        var bindings = observer.Parameters.ToImmutableSortedDictionary(
            parameter => parameter.Name, parameter => root.Bindings[parameter.Name], StringComparer.Ordinal);
        var observationStep = new PlanNode(nextId, observed, PlanNodeKind.Capability,
            evaluator.Evaluate(observed, asOf), "Acquire current vendor evidence when needed.", [],
            observer.Cost, observer.Id, observer.Version, observer.Kind, bindings);
        var ruleStep = new PlanNode(nextId + 1, root.Condition, PlanNodeKind.Rule, evaluator.Evaluate(root.Condition, asOf),
            "Apply the receipt rule to verified prerequisites.", [.. root.Dependencies, observationStep.Id],
            0, rule.Id, rule.Version, null, root.Bindings);
        var expanded = new PlanCandidate(ruleStep.Id,
            [.. candidate.Nodes.Where(node => node.Id != root.Id), observationStep, ruleStep],
            candidate.Cost - root.Cost + observer.Cost);
        return new(root, observationStep, expanded);
    }

    private static IEnumerable<Condition> Atoms(Expression expression) => expression switch
    {
        Expression.Atom atom => [atom.Condition],
        Expression.And and => Atoms(and.Left).Concat(Atoms(and.Right)),
        _ => throw new ArgumentException("The receipt composition requires a conjunction.")
    };
}
