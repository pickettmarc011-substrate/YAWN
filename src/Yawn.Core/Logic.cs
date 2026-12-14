using System.Collections.Immutable;
using System.Text.Json;

namespace Yawn.Core;

public enum Truth { Unknown, Satisfied, Unsatisfied }
public enum CapabilityKind { Observe, Compute, Interpret, Act, Composite }

public sealed record Parameter(string Name, string Type);
public sealed record Term(string Type, string Value, bool IsVariable)
{
    public static Term Variable(string type, string name) => new(type, name, true);
    public static Term Constant(string type, string value) => new(type, value, false);
}

public sealed class Condition(string predicate, IEnumerable<Term> arguments, bool negated = false)
    : IEquatable<Condition>
{
    public string Predicate { get; } = predicate;
    public ImmutableArray<Term> Arguments { get; } = [.. arguments];
    public bool Negated { get; } = negated;
    public bool IsGround => Arguments.All(term => !term.IsVariable);

    public Condition Negate() => new(Predicate, Arguments, !Negated);

    public Condition Bind(IReadOnlyDictionary<string, Term> bindings) =>
        new(Predicate, Arguments.Select(term =>
            term.IsVariable && bindings.TryGetValue(term.Value, out var value) ? value : term), Negated);

    public string CanonicalKey() => JsonSerializer.Serialize(new
    {
        Predicate,
        Negated,
        Arguments
    });

    public bool Equals(Condition? other) =>
        other is not null && Predicate == other.Predicate && Negated == other.Negated &&
        Arguments.SequenceEqual(other.Arguments);

    public override bool Equals(object? obj) => obj is Condition other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Predicate, StringComparer.Ordinal);
        hash.Add(Negated);
        foreach (var term in Arguments)
            hash.Add(term);
        return hash.ToHashCode();
    }

    public override string ToString()
    {
        var arguments = string.Join(", ", Arguments.Select(term =>
            term.IsVariable ? $"?{term.Value}:{term.Type}" : $"{term.Value}:{term.Type}"));
        return $"{(Negated ? "NOT " : "")}{Predicate}({arguments})";
    }
}

public abstract record Expression
{
    private Expression() { }

    public Expression Bind(IReadOnlyDictionary<string, Term> bindings) => this switch
    {
        Atom atom => new Atom(atom.Condition.Bind(bindings)),
        And and => new And(and.Left.Bind(bindings), and.Right.Bind(bindings)),
        Or or => new Or(or.Left.Bind(bindings), or.Right.Bind(bindings)),
        Not not => new Not(not.Operand.Bind(bindings)),
        _ => throw new InvalidOperationException("Unknown expression kind.")
    };

    public sealed record Atom(Condition Condition) : Expression;
    public sealed record And(Expression Left, Expression Right) : Expression;
    public sealed record Or(Expression Left, Expression Right) : Expression;
    public sealed record Not(Expression Operand) : Expression;
}

public static class Kleene
{
    public static Truth Not(Truth value) => value switch
    {
        Truth.Satisfied => Truth.Unsatisfied,
        Truth.Unsatisfied => Truth.Satisfied,
        _ => Truth.Unknown
    };

    public static Truth And(Truth left, Truth right) =>
        left == Truth.Unsatisfied || right == Truth.Unsatisfied ? Truth.Unsatisfied :
        left == Truth.Satisfied && right == Truth.Satisfied ? Truth.Satisfied : Truth.Unknown;

    public static Truth Or(Truth left, Truth right) =>
        left == Truth.Satisfied || right == Truth.Satisfied ? Truth.Satisfied :
        left == Truth.Unsatisfied && right == Truth.Unsatisfied ? Truth.Unsatisfied : Truth.Unknown;
}

public static class Unification
{
    public static ImmutableSortedDictionary<string, Term>? Match(Condition pattern, Condition ground)
    {
        if (!ground.IsGround)
            throw new ArgumentException("The target must be ground.", nameof(ground));

        if (pattern.Predicate != ground.Predicate || pattern.Negated != ground.Negated ||
            pattern.Arguments.Length != ground.Arguments.Length)
            return null;

        var bindings = ImmutableSortedDictionary.CreateBuilder<string, Term>(StringComparer.Ordinal);
        foreach (var (term, value) in pattern.Arguments.Zip(ground.Arguments))
        {
            if (term.Type != value.Type)
                return null;
            if (!term.IsVariable)
            {
                if (term != value)
                    return null;
                continue;
            }

            if (bindings.TryGetValue(term.Value, out var previous) && previous != value)
                return null;
            bindings[term.Value] = value;
        }

        return bindings.ToImmutable();
    }
}
