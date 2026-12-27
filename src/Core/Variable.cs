using System.Text;

namespace NGql.Core;

/// <summary>
///     Represents a variable in GraphQL query.
/// </summary>
public readonly struct Variable : IComparable, IComparable<Variable>, IEquatable<Variable>
{
    /// <summary>
    /// Name of the variable.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Type of the variable.
    /// </summary>
    public string Type { get; }

    public Variable(string name, string type)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Variable name cannot be null or whitespace.", nameof(name));
        }

        if (!name.StartsWith('$'))
        {
            throw new ArgumentException("Variable name must start with '$'.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(type))
        {
            throw new ArgumentException("Variable type cannot be null or whitespace.", nameof(type));
        }

        Name = name;
        Type = type;
    }

    public override string ToString() => $"{Name}:{Type}";

    public int CompareTo(object? obj)
    {
        return obj switch
        {
            null => 1,
            Variable variable => CompareTo(variable),
            _ => throw new ArgumentException($"Object must be of type {nameof(Variable)}")
        };
    }

    public int CompareTo(Variable other)
    {
        var nameComparison = string.Compare(Name, other.Name, StringComparison.OrdinalIgnoreCase);
        return nameComparison != 0 ? nameComparison : string.Compare(Type, other.Type, StringComparison.OrdinalIgnoreCase);
    }

    // Public equality historically ignores case, but GraphQL distinguishes both names and types.
    internal bool HasSameDeclaration(Variable other) => Name == other.Name && Type == other.Type;

    internal void Print(StringBuilder builder, string key, bool isRootElement)
    {
        builder.Append(isRootElement ? Name : key);
        builder.Append(':');
        builder.Append(isRootElement ? Type : Name);
    }

    public static bool operator ==(Variable left, Variable right) => left.Equals(right);
    public static bool operator !=(Variable left, Variable right) => !left.Equals(right);

    public static bool operator <(Variable left, Variable right) => left.CompareTo(right) < 0;
    public static bool operator >(Variable left, Variable right) => left.CompareTo(right) > 0;

    public static bool operator <=(Variable left, Variable right) => left.CompareTo(right) <= 0;
    public static bool operator >=(Variable left, Variable right) => left.CompareTo(right) >= 0;

    public override bool Equals(object? obj) => CompareTo(obj) == 0;

    public bool Equals(Variable other) => CompareTo(other) == 0;

    // Constructor rejects null/whitespace name/type, so neither field is null here.
    // Comparer-based hashing matches the OrdinalIgnoreCase equality in CompareTo without
    // allocating uppercase copies of both strings on every call.
    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Name),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Type));
}
