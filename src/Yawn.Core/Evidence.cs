namespace Yawn.Core;

public sealed record Observation(
    string Id, Condition GroundCondition, Truth Value, string Source, string AcquisitionMethod,
    DateTimeOffset ObservedAt, DateTimeOffset? ExpiresAt, string EvidenceReference);

public sealed class EvidenceStore(Registry registry)
{
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);
    private readonly Dictionary<Condition, List<Observation>> byCondition = [];

    public void Add(Observation observation)
    {
        registry.ValidateGround(observation.GroundCondition);
        if (!Enum.IsDefined(observation.Value) ||
            observation.ExpiresAt <= observation.ObservedAt ||
            string.IsNullOrWhiteSpace(observation.Id) ||
            string.IsNullOrWhiteSpace(observation.Source) ||
            string.IsNullOrWhiteSpace(observation.AcquisitionMethod) ||
            string.IsNullOrWhiteSpace(observation.EvidenceReference))
            throw new ArgumentException("Invalid observation metadata.", nameof(observation));
        if (!ids.Add(observation.Id))
            throw new ArgumentException($"Duplicate observation ID: {observation.Id}.");

        var atom = Atom(observation.GroundCondition);
        if (!byCondition.TryGetValue(atom, out var observations))
            byCondition.Add(atom, observations = []);
        observations.Add(observation);
    }

    public IReadOnlyList<Observation> Read(Condition condition) =>
        byCondition.TryGetValue(Atom(condition), out var observations) ? observations.AsReadOnly() : [];

    private static Condition Atom(Condition condition) => condition.Negated ? condition.Negate() : condition;
}

public enum EvidenceStatus { Missing, NotCurrent, Inconclusive, Conflicting, Supported }

public sealed record Evaluation(Truth Value, EvidenceStatus Status, IReadOnlyList<string> CurrentObservationIds);

public sealed class EvidenceEvaluator(Registry registry, EvidenceStore store, TimeProvider clock)
{
    public DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public Evaluation Evaluate(Condition condition) => Evaluate(condition, GetUtcNow());

    public Evaluation Evaluate(Condition condition, DateTimeOffset asOf)
    {
        registry.ValidateGround(condition);
        var history = store.Read(condition);
        var current = history.Where(item => item.ObservedAt <= asOf &&
            (item.ExpiresAt is null || asOf < item.ExpiresAt)).ToArray();
        var ids = current.Select(item => item.Id).Order(StringComparer.Ordinal).ToArray();
        if (current.Length == 0)
            return new(Truth.Unknown, history.Count == 0 ? EvidenceStatus.Missing : EvidenceStatus.NotCurrent, ids);

        var claims = current.Select(item => item.GroundCondition.Negated == condition.Negated
                ? item.Value : Kleene.Not(item.Value))
            .Where(value => value != Truth.Unknown).Distinct().ToArray();
        return claims.Length switch
        {
            0 => new(Truth.Unknown, EvidenceStatus.Inconclusive, ids),
            1 => new(claims[0], EvidenceStatus.Supported, ids),
            _ => new(Truth.Unknown, EvidenceStatus.Conflicting, ids)
        };
    }

    public Truth Evaluate(Expression expression) => Evaluate(expression, GetUtcNow());

    private Truth Evaluate(Expression expression, DateTimeOffset asOf) => expression switch
    {
        Expression.Atom atom => Evaluate(atom.Condition, asOf).Value,
        Expression.And and => Kleene.And(Evaluate(and.Left, asOf), Evaluate(and.Right, asOf)),
        Expression.Or or => Kleene.Or(Evaluate(or.Left, asOf), Evaluate(or.Right, asOf)),
        Expression.Not not => Kleene.Not(Evaluate(not.Operand, asOf)),
        _ => throw new ArgumentException("Expected a valid expression.", nameof(expression))
    };
}
