using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace NGql.Core.Abstractions;

/// <summary>
/// A live view even when query aliases require a new dictionary comparer. For mutation
/// roots expose the original field name whenever it identifies one write unambiguously.
/// </summary>
internal sealed class RootFields(QueryDefinition owner)
    : IReadOnlyDictionary<string, FieldDefinition>
{
    // All builders over this definition share one revision, including retained callbacks.
    internal int PathLookupVersion { get; private set; }
    internal void InvalidatePaths() => PathLookupVersion++;

    private bool IsMutation => owner.OperationType == OperationType.Mutation;
    public int Count => owner.FieldsInternal.Count;
    public IEnumerable<FieldDefinition> Values => owner.FieldsInternal.Values;
    public IEnumerable<string> Keys => IsMutation ? this.Select(pair => pair.Key) : owner.FieldsInternal.Keys;

    public FieldDefinition this[string key] => TryGetValue(key, out var value)
        ? value : throw new KeyNotFoundException($"Field '{key}' was not found.");

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out FieldDefinition value)
    {
        var roots = owner.FieldsInternal;
        if (roots.TryGetValue(key, out value)) return true;
        if (!IsMutation) return false;
        // The legacy dictionary was case-insensitive and retained the first root by name.
        value = FindByName(roots, key);
        return value != null;
    }

    private static FieldDefinition? FindByName(Dictionary<string, FieldDefinition> roots, string key)
        => roots.Values.FirstOrDefault(field => field.Name.Equals(key, StringComparison.OrdinalIgnoreCase));

    public IEnumerator<KeyValuePair<string, FieldDefinition>> GetEnumerator()
        => IsMutation ? EnumerateWrites(owner.FieldsInternal) : owner.FieldsInternal.GetEnumerator();

    private static IEnumerator<KeyValuePair<string, FieldDefinition>> EnumerateWrites(Dictionary<string, FieldDefinition> writes)
    {
        var repeated = writes.Count > 1
            ? writes.Values.GroupBy(field => field.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var (key, field) in writes)
        {
            var useAlias = repeated?.Contains(field.Name) == true || writes.ContainsKey(field.Name);
            yield return new(useAlias ? key : field.Name, field);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
