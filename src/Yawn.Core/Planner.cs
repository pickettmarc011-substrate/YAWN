using System.Collections.Immutable;
using System.Text.Json;

namespace Yawn.Core;

public sealed record SearchLimits(int MaxDepth = 16, int MaxCandidates = 20, int MaxExpansions = 2_000);
public enum SearchLimit { Depth, Candidates, Expansions }
public enum PlanNodeKind { Evidence, Unresolved, Capability, Rule }
public sealed record PlanInput(string CapabilityId, string Parameter, Term Value);

public sealed record PlanNode(
    int Id, Condition Condition, PlanNodeKind Kind, Evaluation CurrentEvidence,
    string Explanation, ImmutableArray<int> Dependencies, int Cost,
    string? ProducerId, int? ProducerVersion, CapabilityKind? CapabilityKind,
    ImmutableSortedDictionary<string, Term> Bindings);

public sealed record PlanCandidate(int RootId, ImmutableArray<PlanNode> Nodes, long Cost)
{
    public IEnumerable<PlanNode> Unresolved => Nodes.Where(node => node.Kind == PlanNodeKind.Unresolved);
    public bool StructurallyResolved => !Unresolved.Any();
}

public sealed record PlanningResult(
    DateTimeOffset AsOf, Evaluation GoalEvidence, ImmutableArray<PlanCandidate> Candidates,
    ImmutableArray<SearchLimit> LimitsReached, int Expansions);

public sealed class Planner
{
    private static readonly ImmutableSortedDictionary<string, Term> EmptyBindings =
        ImmutableSortedDictionary.Create<string, Term>(StringComparer.Ordinal);
    private readonly Registry registry;
    private readonly EvidenceEvaluator evaluator;
    private readonly ILookup<(string Predicate, bool Negated), Producer> producers;

    public Planner(Registry registry, EvidenceEvaluator evaluator)
    {
        this.registry = registry;
        this.evaluator = evaluator;
        producers = registry.Capabilities.SelectMany(capability =>
                capability.PossibleEffects.Distinct().Select(effect => new Producer(effect, capability, null)))
            .Concat(registry.Rules.Select(rule => new Producer(rule.Conclusion, null, rule)))
            .OrderBy(producer => producer.Cost)
            .ThenBy(producer => producer.Id, StringComparer.Ordinal)
            .ThenBy(producer => producer.Capability is null)
            .ThenBy(producer => producer.Effect.CanonicalKey(), StringComparer.Ordinal)
            .ToLookup(producer => (producer.Effect.Predicate, producer.Effect.Negated));
    }

    public PlanningResult Find(Condition goal, SearchLimits? limits = null, IEnumerable<PlanInput>? inputs = null)
    {
        registry.ValidateGround(goal);
        limits ??= new();
        if (limits.MaxDepth < 0 || limits.MaxCandidates < 1 || limits.MaxExpansions < 1)
            throw new ArgumentOutOfRangeException(nameof(limits));

        var inputMap = (inputs ?? []).ToDictionary(input => (input.CapabilityId, input.Parameter), input => input.Value);
        foreach (var ((id, name), value) in inputMap)
        {
            var capability = registry.Capabilities.FirstOrDefault(item => item.Id == id);
            registry.ValidateConstant(value);
            if (capability is null || capability.Inputs.IsDefaultOrEmpty ||
                !capability.Inputs.Contains(name, StringComparer.Ordinal) ||
                capability.Parameters.First(parameter => parameter.Name == name).Type != value.Type)
                throw new ArgumentException($"Invalid planner input for {id}.{name}.", nameof(inputs));
        }

        return new Search(this, limits, inputMap).Run(goal);
    }

    private sealed record Producer(Condition Effect, CapabilityContract? Capability, RuleDefinition? Rule)
    {
        public string Id => Capability?.Id ?? Rule!.Id;
        public int Version => Capability?.Version ?? Rule!.Version;
        public int Cost => Capability?.Cost ?? 0;
        public ImmutableArray<Parameter> Parameters => Capability?.Parameters ?? Rule!.Parameters;
    }

    private sealed class Search(Planner planner, SearchLimits limits, Dictionary<(string, string), Term> inputs)
    {
        private readonly DateTimeOffset asOf = planner.evaluator.GetUtcNow();
        private readonly Dictionary<Condition, Evaluation> evaluations = [];
        private readonly HashSet<SearchLimit> limitsReached = [];
        private readonly Dictionary<(Condition, PlanNodeKind, string, string, string), PlanNode> interned = [];
        private readonly List<PlanNode> nodes = [];
        private int expansions;

        public PlanningResult Run(Condition goal)
        {
            var goalEvidence = Evaluate(goal);
            var candidates = new List<PlanCandidate>();
            var roots = new HashSet<int>();
            foreach (var root in Resolve(goal, ImmutableHashSet<Condition>.Empty, 0))
            {
                if (!roots.Add(root))
                    continue;
                if (candidates.Count == limits.MaxCandidates)
                {
                    limitsReached.Add(SearchLimit.Candidates);
                    break;
                }

                // Edges point to earlier interned nodes, so sorting IDs gives dependency order.
                var visited = new SortedSet<int>();
                var pending = new Stack<int>();
                pending.Push(root);
                while (pending.TryPop(out var id))
                {
                    if (visited.Add(id))
                        foreach (var dependency in nodes[id].Dependencies)
                            pending.Push(dependency);
                }
                ImmutableArray<PlanNode> graph = [.. visited.Select(id => nodes[id])];
                candidates.Add(new(root, graph, graph.Sum(node => (long)node.Cost)));
            }

            return new(asOf, goalEvidence, [.. candidates.OrderByDescending(plan => plan.StructurallyResolved)
                .ThenBy(plan => plan.Cost).ThenBy(plan => plan.RootId)], [.. limitsReached.Order()], expansions);
        }

        private IEnumerable<int> Resolve(Condition condition, ImmutableHashSet<Condition> ancestors, int depth)
        {
            if (!SpendExpansion())
                yield break;

            var evidence = Evaluate(condition);
            if (evidence.Value == Truth.Satisfied)
            {
                yield return AddNode(condition, PlanNodeKind.Evidence, "Supported by current evidence.", []);
                yield break;
            }
            if (ancestors.Contains(condition))
            {
                yield return AddNode(condition, PlanNodeKind.Unresolved, "Cycle through the same grounded condition.", []);
                yield break;
            }

            var hasBinding = false;
            var matching = planner.producers[(condition.Predicate, condition.Negated)];
            foreach (var producer in matching)
            {
                if (!SpendExpansion())
                    yield break;
                var match = Unification.Match(producer.Effect, condition);
                if (match is null)
                    continue;

                foreach (var bindings in Bind(producer, match, 0))
                {
                    hasBinding = true;
                    if (depth == limits.MaxDepth)
                    {
                        limitsReached.Add(SearchLimit.Depth);
                        yield return AddNode(condition, PlanNodeKind.Unresolved, "Producer depth limit reached.", []);
                        yield break;
                    }

                    var path = ancestors.Add(condition);
                    var dependencies = producer.Rule is { } rule
                        ? ResolveExpression(rule.Premise, bindings, path, depth + 1, false)
                        : ResolveAll(producer.Capability!.Requires, 0, bindings, path, depth + 1);

                    foreach (var children in dependencies)
                    {
                        var kind = producer.Rule is null ? PlanNodeKind.Capability : PlanNodeKind.Rule;
                        var explanation = producer.Capability?.Kind switch
                        {
                            CapabilityKind.Observe => "May acquire evidence for this condition.",
                            CapabilityKind.Composite => "May establish this condition through its child steps.",
                            null => "Derives the conclusion if the premise is established.",
                            _ => "Declares this condition as a possible effect."
                        };
                        yield return AddNode(condition, kind, explanation, children, producer, bindings);
                    }
                }
                if (limitsReached.Contains(SearchLimit.Expansions))
                    yield break;
            }
            if (!hasBinding)
                yield return AddNode(condition, PlanNodeKind.Unresolved,
                    $"No applicable producer. Evidence is {evidence.Status} ({evidence.Value}).", []);
        }

        private IEnumerable<ImmutableSortedDictionary<string, Term>> Bind(Producer producer,
            ImmutableSortedDictionary<string, Term> bindings, int index)
        {
            if (index == producer.Parameters.Length)
            {
                yield return bindings;
                yield break;
            }
            if (!SpendExpansion())
                yield break;

            var parameter = producer.Parameters[index];
            Term? supplied = null;
            if (producer.Capability is not null)
                inputs.TryGetValue((producer.Id, parameter.Name), out supplied);
            if (bindings.TryGetValue(parameter.Name, out var matched))
            {
                if (supplied is null || supplied == matched)
                    foreach (var complete in Bind(producer, bindings, index + 1))
                        yield return complete;
                yield break;
            }

            var choices = supplied is null ? planner.registry.Domain(parameter.Type) : [supplied];
            foreach (var choice in choices)
            {
                if (!SpendExpansion())
                    yield break;
                foreach (var complete in Bind(producer, bindings.Add(parameter.Name, choice), index + 1))
                    yield return complete;
                if (limitsReached.Contains(SearchLimit.Expansions))
                    yield break;
            }
        }

        private IEnumerable<ImmutableArray<int>> ResolveAll(ImmutableArray<Condition> requirements, int index,
            ImmutableSortedDictionary<string, Term> bindings, ImmutableHashSet<Condition> ancestors, int depth)
        {
            if (index == requirements.Length)
            {
                yield return [];
                yield break;
            }
            foreach (var first in Resolve(requirements[index].Bind(bindings), ancestors, depth))
                foreach (var rest in ResolveAll(requirements, index + 1, bindings, ancestors, depth))
                {
                    if (!SpendExpansion())
                        yield break;
                    yield return rest.Insert(0, first);
                }
        }

        private IEnumerable<ImmutableArray<int>> ResolveExpression(Expression expression,
            ImmutableSortedDictionary<string, Term> bindings, ImmutableHashSet<Condition> ancestors,
            int depth, bool negated)
        {
            if (!SpendExpansion())
                return [];

            IEnumerable<ImmutableArray<int>> ResolveChild(Expression child) =>
                ResolveExpression(child, bindings, ancestors, depth, negated);

            // De Morgan's laws hold in strong Kleene logic. Push negation down to the atoms.
            return expression switch
            {
                Expression.Atom atom => Resolve((negated ? atom.Condition.Negate() : atom.Condition)
                    .Bind(bindings), ancestors, depth).Select(id => ImmutableArray.Create(id)),
                Expression.Not not => ResolveExpression(not.Operand, bindings, ancestors, depth, !negated),
                Expression.And conjunction when !negated =>
                    Product(ResolveChild(conjunction.Left), () => ResolveChild(conjunction.Right)),
                Expression.Or disjunction when negated =>
                    Product(ResolveChild(disjunction.Left), () => ResolveChild(disjunction.Right)),
                Expression.And conjunction => Alternatives(conjunction.Left, conjunction.Right),
                Expression.Or disjunction => Alternatives(disjunction.Left, disjunction.Right),
                _ => throw new InvalidOperationException("Invalid registered expression.")
            };

            IEnumerable<ImmutableArray<int>> Alternatives(Expression left, Expression right)
            {
                foreach (var result in ResolveChild(left))
                    yield return result;
                foreach (var result in ResolveChild(right))
                    yield return result;
            }
        }

        private IEnumerable<ImmutableArray<int>> Product(IEnumerable<ImmutableArray<int>> left,
            Func<IEnumerable<ImmutableArray<int>>> right)
        {
            foreach (var first in left)
                foreach (var second in right())
                {
                    if (!SpendExpansion())
                        yield break;
                    yield return first.AddRange(second);
                }
        }

        private bool SpendExpansion()
        {
            if (expansions < limits.MaxExpansions)
            {
                expansions++;
                return true;
            }
            limitsReached.Add(SearchLimit.Expansions);
            return false;
        }

        private Evaluation Evaluate(Condition condition)
        {
            if (!evaluations.TryGetValue(condition, out var evidence))
            {
                evidence = planner.evaluator.Evaluate(condition, asOf);
                evaluations.Add(condition, evidence);
            }
            return evidence;
        }

        private int AddNode(Condition condition, PlanNodeKind kind, string explanation,
            ImmutableArray<int> dependencies, Producer? producer = null,
            ImmutableSortedDictionary<string, Term>? bindings = null)
        {
            bindings ??= EmptyBindings;
            dependencies = [.. dependencies.Distinct().Order()];
            var key = (condition, kind, producer?.Id ?? explanation,
                JsonSerializer.Serialize(bindings), string.Join(",", dependencies));
            if (interned.TryGetValue(key, out var existing))
                return existing.Id;

            var node = new PlanNode(nodes.Count, condition, kind, Evaluate(condition), explanation, dependencies,
                producer?.Cost ?? 0, producer?.Id, producer?.Version, producer?.Capability?.Kind, bindings);
            interned.Add(key, node);
            nodes.Add(node);
            return node.Id;
        }
    }
}
