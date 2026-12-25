namespace NGql.Core.Abstractions;

// What System.Text.Json writes for the model's collections: null, and therefore omitted, when
// there is nothing in them. Keeps the public getters non-null without serializing empty stand-ins.
internal static class SerializedCollection
{
    internal static IReadOnlyDictionary<string, T>? NonEmpty<T>(IReadOnlyDictionary<string, T>? items)
        => items is { Count: > 0 } ? items : null;

    internal static IReadOnlyList<T>? NonEmpty<T>(IReadOnlyList<T>? items)
        => items is { Count: > 0 } ? items : null;
}
