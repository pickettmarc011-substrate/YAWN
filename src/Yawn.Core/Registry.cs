using System.Collections.Immutable;

namespace Yawn.Core;

public sealed record TermType(string Name, ImmutableArray<string> Domain = default);
public sealed record PredicateDefinition(string Name, ImmutableArray<Parameter> Parameters);
public sealed record CapabilityContract(
    string Id, int Version, CapabilityKind Kind, ImmutableArray<Parameter> Parameters,
    ImmutableArray<Condition> Requires, ImmutableArray<Condition> PossibleEffects,
    int Cost = 1, ImmutableArray<string> Inputs = default);
public sealed record RuleDefinition(
    string Id, int Version, ImmutableArray<Parameter> Parameters,
    Expression Premise, Condition Conclusion);

// One immutable active snapshot. Each capability or rule ID has one selected version.
public sealed class Registry
{
    private readonly ImmutableDictionary<string, TermType> types;
    private readonly ImmutableDictionary<string, PredicateDefinition> predicates;

    public ImmutableArray<CapabilityContract> Capabilities { get; }
    public ImmutableArray<RuleDefinition> Rules { get; }

    public Registry(IEnumerable<TermType> types, IEnumerable<PredicateDefinition> predicates,
        IEnumerable<CapabilityContract> capabilities, IEnumerable<RuleDefinition>? rules = null)
    {
        this.types = types.ToImmutableDictionary(type => type.Name, StringComparer.Ordinal);
        foreach (var type in this.types.Values)
        {
            ValidateName(type.Name);
            if (!type.Domain.IsDefaultOrEmpty)
                foreach (var value in type.Domain)
                    ValidateValue(value);
        }

        this.predicates = predicates.ToImmutableDictionary(predicate => predicate.Name, StringComparer.Ordinal);
        foreach (var predicate in this.predicates.Values)
        {
            ValidateName(predicate.Name);
            ValidateParameters(predicate.Parameters);
        }

        Capabilities = [.. capabilities.ToImmutableDictionary(item => item.Id, StringComparer.Ordinal)
            .Values.OrderBy(item => item.Id, StringComparer.Ordinal)];
        Rules = [.. (rules ?? []).ToImmutableDictionary(item => item.Id, StringComparer.Ordinal)
            .Values.OrderBy(item => item.Id, StringComparer.Ordinal)];

        foreach (var capability in Capabilities)
        {
            ValidateVersion(capability.Id, capability.Version);
            if (!Enum.IsDefined(capability.Kind) || capability.Cost < 0 ||
                capability.PossibleEffects.IsDefaultOrEmpty || capability.Requires.IsDefault)
                throw new ArgumentException($"Invalid contract for {capability.Id}.");

            var parameters = ValidateParameters(capability.Parameters);
            var inputs = capability.Inputs.IsDefault ? [] : capability.Inputs;
            if (inputs.Distinct(StringComparer.Ordinal).Count() != inputs.Length ||
                inputs.Any(input => !parameters.ContainsKey(input)))
                throw new ArgumentException($"Invalid declared inputs for {capability.Id}.");

            var conditions = capability.Requires.Concat(capability.PossibleEffects).ToArray();
            foreach (var condition in conditions)
                ValidateCondition(condition, parameters);
            ValidateUsedParameters(capability.Id, parameters, conditions);
            foreach (var effect in capability.PossibleEffects)
                ValidateBindingSources(capability.Id, parameters, effect, inputs);
        }

        foreach (var rule in Rules)
        {
            ValidateVersion(rule.Id, rule.Version);
            var parameters = ValidateParameters(rule.Parameters);
            var conditions = Atoms(rule.Premise).Append(rule.Conclusion).ToArray();
            foreach (var condition in conditions)
                ValidateCondition(condition, parameters);
            ValidateUsedParameters(rule.Id, parameters, conditions);
            ValidateBindingSources(rule.Id, parameters, rule.Conclusion, []);
        }
    }

    public void ValidateGround(Condition condition) => ValidateCondition(condition, null);

    public void ValidateConstant(Term term)
    {
        if (term.IsVariable || !types.ContainsKey(term.Type))
            throw new ArgumentException($"Expected a constant of a registered type: {term}.");
        ValidateValue(term.Value);
    }

    internal IEnumerable<Term> Domain(string type)
    {
        var values = types[type].Domain;
        return values.IsDefaultOrEmpty ? [] : values.Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Select(value => Term.Constant(type, value));
    }

    private Dictionary<string, string> ValidateParameters(ImmutableArray<Parameter> parameters)
    {
        if (parameters.IsDefault)
            throw new ArgumentException("Specify the parameters, using an empty array for zero parameters.");

        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            ValidateName(parameter.Name);
            if (!types.ContainsKey(parameter.Type) || !byName.TryAdd(parameter.Name, parameter.Type))
                throw new ArgumentException($"Unknown parameter type or duplicate name: {parameter}.");
        }
        return byName;
    }

    private void ValidateCondition(Condition condition, Dictionary<string, string>? variables)
    {
        if (!predicates.TryGetValue(condition.Predicate, out var predicate))
            throw new ArgumentException($"Unknown predicate: {condition.Predicate}.");
        if (predicate.Parameters.Length != condition.Arguments.Length)
            throw new ArgumentException($"Incorrect arity for {condition.Predicate}.");

        foreach (var (argument, parameter) in condition.Arguments.Zip(predicate.Parameters))
        {
            if (argument.Type != parameter.Type)
                throw new ArgumentException($"Incorrect argument type for {condition}.");
            if (argument.IsVariable)
            {
                if (variables is null || !variables.TryGetValue(argument.Value, out var type) || type != argument.Type)
                    throw new ArgumentException($"Undeclared or incorrectly typed variable in {condition}.");
            }
            else
            {
                ValidateConstant(argument);
            }
        }
    }

    private static void ValidateUsedParameters(string id, Dictionary<string, string> parameters,
        IEnumerable<Condition> conditions)
    {
        var used = conditions.SelectMany(condition => condition.Arguments)
            .Where(term => term.IsVariable).Select(term => term.Value).ToHashSet(StringComparer.Ordinal);
        if (parameters.Keys.Any(parameter => !used.Contains(parameter)))
            throw new ArgumentException($"Unused parameter in {id}.");
    }

    private void ValidateBindingSources(string id, Dictionary<string, string> parameters,
        Condition effect, ImmutableArray<string> inputs)
    {
        var inEffect = effect.Arguments.Where(term => term.IsVariable)
            .Select(term => term.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, type) in parameters)
        {
            if (!inEffect.Contains(name) && !inputs.Contains(name, StringComparer.Ordinal) &&
                types[type].Domain.IsDefaultOrEmpty)
                throw new ArgumentException($"No binding source for {id}.{name} via {effect}.");
        }
    }

    private static IEnumerable<Condition> Atoms(Expression expression) => expression switch
    {
        Expression.Atom atom => [atom.Condition],
        Expression.And and => Atoms(and.Left).Concat(Atoms(and.Right)),
        Expression.Or or => Atoms(or.Left).Concat(Atoms(or.Right)),
        Expression.Not not => Atoms(not.Operand),
        _ => throw new ArgumentException("A rule must have a valid premise.")
    };

    private static void ValidateVersion(string id, int version)
    {
        ValidateName(id);
        if (version < 1)
            throw new ArgumentException($"Version must be positive for {id}.");
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Expected a nonblank name.");
        ValidateValue(name);
    }

    private static void ValidateValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i]))
                continue;
            if (i + 1 >= value.Length || !char.IsSurrogatePair(value[i], value[i + 1]))
                throw new ArgumentException("Constants must contain valid Unicode.");
            i++;
        }
    }
}
