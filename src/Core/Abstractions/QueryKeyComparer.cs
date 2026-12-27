namespace NGql.Core.Abstractions;

// Use exact matching only for response keys that occur in multiple casings.
// Unrelated query field names keep their legacy case-insensitive lookup.
internal sealed class QueryKeyComparer : IEqualityComparer<string>
#if NET9_0_OR_GREATER
    , IAlternateEqualityComparer<ReadOnlySpan<char>, string>
#endif
{
    private readonly HashSet<string> _exact;

    internal QueryKeyComparer(IEqualityComparer<string> previous, string alias)
    {
        _exact = previous is QueryKeyComparer comparer
            ? new(comparer._exact, StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);
        _exact.Add(alias);
    }

    public bool Equals(string? x, string? y)
        => x == y || (x is not null && x.Equals(y, StringComparison.OrdinalIgnoreCase) && !_exact.Contains(x));

    public int GetHashCode(string key) => StringComparer.OrdinalIgnoreCase.GetHashCode(key);

#if NET9_0_OR_GREATER
    public bool Equals(ReadOnlySpan<char> alternate, string other)
        => alternate.SequenceEqual(other) ||
           (alternate.Equals(other, StringComparison.OrdinalIgnoreCase) && !_exact.Contains(other));

    public int GetHashCode(ReadOnlySpan<char> alternate) => string.GetHashCode(alternate, StringComparison.OrdinalIgnoreCase);
    public string Create(ReadOnlySpan<char> alternate) => alternate.ToString();
#endif
}
