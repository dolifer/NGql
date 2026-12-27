using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using NGql.Core.Abstractions;

namespace NGql.Core.Features;

/// <summary>
/// Hashes a compact, unambiguous encoding of the query model. Absent collections are skipped,
/// and every value that is not a plain JSON scalar is tagged with its kind.
/// </summary>
internal sealed class QueryHasher
{
    private const int MaxRetainedCapacity = 256 * 1024;

    [ThreadStatic] private static QueryHasher? _cached;

    private readonly ArrayBufferWriter<byte> _buffer = new(1024);
    private readonly Utf8JsonWriter _writer;
    private readonly WeakReference<QueryDefinition?> _previousQuery = new(null);
    private bool _reuseCursors;
    private ConditionalWeakTable<IEnumerable<Variable>, IEnumerator<Variable>>? _variableCursors;
    private ConditionalWeakTable<IEnumerable<KeyValuePair<string, object?>>, IEnumerator<KeyValuePair<string, object?>>>? _mapCursors;

    private QueryHasher() => _writer = new Utf8JsonWriter(_buffer);

    internal static byte[] Hash(QueryDefinition query)
    {
        var result = new byte[SHA256.HashSizeInBytes];
        TryHash(query, result, out _);
        return result;
    }

    internal static bool TryHash(QueryDefinition query, Span<byte> destination, out int bytesWritten)
    {
        if (destination.Length < SHA256.HashSizeInBytes)
        {
            bytesWritten = 0;
            return false;
        }

        // Taken rather than borrowed: serializing a metadata object may hash another query.
        var encoder = _cached ?? new QueryHasher();
        _cached = null;

        encoder.WriteQuery(query);
        encoder._writer.Flush();
        bytesWritten = SHA256.HashData(encoder._buffer.WrittenSpan, destination);

        if (encoder._buffer.Capacity <= MaxRetainedCapacity)
        {
            encoder._buffer.ResetWrittenCount();
            encoder._writer.Reset();
            _cached = encoder;
        }

        return true;
    }

    private void WriteQuery(QueryDefinition query)
    {
        // A query built and hashed once pays only for normal typed traversal. Admit
        // cursors to the weak tables when the same query is hashed consecutively.
        _reuseCursors = _previousQuery.TryGetTarget(out var previous) && ReferenceEquals(previous, query);
        if (!_reuseCursors) _previousQuery.SetTarget(query);

        _writer.WriteStartArray();
        _writer.WriteNumberValue((int)query.OperationType);
        _writer.WriteNumberValue((int)query.MergingStrategy);
        _writer.WriteStringValue(query.Name);
        _writer.WriteStringValue(query.Description);

        _writer.WriteStartArray();
        if (query._fields is { } fields)
        {
            foreach (var field in fields) WriteField(field.Value);
        }
        _writer.WriteEndArray();

        _writer.WriteStartArray();
        if (query.ActiveVariables is { Count: > 0 } variables) WriteVariables(variables);
        _writer.WriteEndArray();

        _writer.WriteStartArray();
        if (query._namedFragments is { } namedFragments)
        {
            foreach (var (_, fragment) in namedFragments)
            {
                _writer.WriteStartObject();
                _writer.WriteString("n"u8, fragment.Name);
                _writer.WriteString("on"u8, fragment.OnType);
                WriteSelections(fragment._fields, fragment._fragments, fragment._spreadFragments);
                _writer.WriteEndObject();
            }
        }
        _writer.WriteEndArray();

        WriteValue(query._metadata is { Count: > 0 } metadata ? metadata : null);
        _writer.WriteEndArray();
    }

    private void WriteField(FieldDefinition field)
    {
        _writer.WriteStartObject();
        _writer.WriteString("n"u8, field.Name);
        if (field._type is { } type) _writer.WriteString("t"u8, type);
        if (field._alias is { } alias) _writer.WriteString("a"u8, alias);
        if (field._arguments is { Count: > 0 } arguments) WriteProperty("g"u8, arguments);
        WriteSelections(field._children, field._fragments, field._spreadFragments);
        WriteDirectives(field._directives);
        if (field._metadata is { Count: > 0 } metadata) WriteProperty("m"u8, metadata);
        _writer.WriteEndObject();
    }

    private void WriteSelections(FieldChildren? fields,
        Dictionary<string, InlineFragmentDefinition>? fragments, List<string>? spreads)
    {
        if (fields is { Count: > 0 })
        {
            _writer.WriteStartArray("f"u8);
            foreach (var child in fields.AsSpan()) WriteField(child);
            _writer.WriteEndArray();
        }

        if (fragments is { Count: > 0 })
        {
            _writer.WriteStartArray("i"u8);
            foreach (var (_, fragment) in fragments)
            {
                _writer.WriteStartObject();
                _writer.WriteString("on"u8, fragment.TypeName);
                WriteSelections(fragment._fields, fragment._fragments, fragment._spreadFragments);
                WriteDirectives(fragment._directives);
                _writer.WriteEndObject();
            }
            _writer.WriteEndArray();
        }

        if (spreads is { Count: > 0 })
        {
            _writer.WriteStartArray("s"u8);
            foreach (var spread in spreads) _writer.WriteStringValue(spread);
            _writer.WriteEndArray();
        }
    }

    private void WriteDirectives(List<FieldDirective>? directives)
    {
        if (directives is not { Count: > 0 }) return;

        _writer.WriteStartArray("d"u8);
        foreach (var directive in directives)
        {
            _writer.WriteStartArray();
            _writer.WriteStringValue(directive.Name);
            WriteValue(directive.Arguments);
            _writer.WriteEndArray();
        }
        _writer.WriteEndArray();
    }

    private void WriteProperty(ReadOnlySpan<byte> name, object value)
    {
        _writer.WritePropertyName(name);
        WriteValue(value);
    }

    private void WriteVariable(Variable variable)
    {
        _writer.WriteStartArray();
        _writer.WriteStringValue("var"u8);
        _writer.WriteStringValue(variable.Name);
        _writer.WriteStringValue(variable.Type);
        _writer.WriteEndArray();
    }

    private void WriteVariables(OperationVariables variables)
    {
        // The two extremes need no traversal stack and already follow declaration order.
        if (variables.Count <= 2)
        {
            WriteVariable(variables.Min);
            if (variables.Count == 2) WriteVariable(variables.Max);
        }
        else if (_reuseCursors)
        {
            var cursor = GetCursor(variables, ref _variableCursors);
            while (cursor.MoveNext()) WriteVariable(cursor.Current);
        }
        else
        {
            foreach (var variable in variables) WriteVariable(variable);
        }
    }

    private void WriteSortedMap(SortedDictionary<string, object?> sorted)
    {
        _writer.WriteStringValue("map"u8);
        if (sorted.Count == 0) return;
        if (_reuseCursors)
        {
            var cursor = GetCursor(sorted, ref _mapCursors);
            while (cursor.MoveNext()) WriteEntry(cursor.Current);
        }
        else
        {
            foreach (var entry in sorted) WriteEntry(entry);
        }
    }

    private void WriteEntry(KeyValuePair<string, object?> entry)
    {
        _writer.WriteStringValue(entry.Key);
        WriteValue(entry.Value);
    }

    private void WriteValue(object? value)
    {
        switch (value)
        {
            case null: _writer.WriteNullValue(); return;
            case Variable variable: WriteVariable(variable); return;
            case string text: _writer.WriteStringValue(text); return;
            case bool flag: _writer.WriteBooleanValue(flag); return;
            case int number: _writer.WriteNumberValue(number); return;
            case long number: _writer.WriteNumberValue(number); return;
            case decimal number: _writer.WriteNumberValue(number); return;
            case double number when double.IsFinite(number): _writer.WriteNumberValue(number); return;
        }

        _writer.WriteStartArray();
        switch (value)
        {
            case EnumValue enumValue:
                _writer.WriteStringValue("enum"u8);
                _writer.WriteStringValue(enumValue.Value);
                break;
            case Type type:
                _writer.WriteStringValue("type"u8);
                _writer.WriteStringValue(type.AssemblyQualifiedName ?? type.ToString());
                break;
            case Dictionary<string, object?> map when map.GetType() == typeof(Dictionary<string, object?>):
                _writer.WriteStringValue("map"u8);
                foreach (var entry in map) WriteEntry(entry);
                break;
            case SortedList<string, object?> list when list.GetType() == typeof(SortedList<string, object?>):
                _writer.WriteStringValue("map"u8);
                for (var i = 0; i < list.Count; ++i)
                {
                    _writer.WriteStringValue(list.GetKeyAtIndex(i));
                    WriteValue(list.GetValueAtIndex(i));
                }
                break;
            case SortedDictionary<string, object?> sorted when sorted.GetType() == typeof(SortedDictionary<string, object?>):
                WriteSortedMap(sorted);
                break;
            case IDictionary dictionary:
                _writer.WriteStringValue("map"u8);
                foreach (DictionaryEntry entry in dictionary)
                {
                    _writer.WriteStringValue(Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                    WriteValue(entry.Value);
                }
                break;
            case IEnumerable items:
                _writer.WriteStringValue("list"u8);
                foreach (var item in items) WriteValue(item);
                break;
            case IFormattable formattable:
                _writer.WriteStringValue(value.GetType().FullName);
                _writer.WriteStringValue(formattable.ToString(value is DateTime or DateTimeOffset or TimeOnly ? "O" : null, CultureInfo.InvariantCulture));
                break;
            default:
                _writer.WriteStringValue(value.GetType().FullName);
                JsonSerializer.Serialize(_writer, value, value.GetType());
                break;
        }
        _writer.WriteEndArray();
    }

    // SortedDictionary and SortedSet allocate a traversal stack even for a struct enumerator.
    // Reuse that stack only within the same encoder. Weak keys let the query be collected.
    // A successful hash exhausts each cursor, and an exception discards the whole encoder.
    private static IEnumerator<T> GetCursor<T>(IEnumerable<T> source,
        ref ConditionalWeakTable<IEnumerable<T>, IEnumerator<T>>? cache)
    {
        cache ??= new();
        if (cache.TryGetValue(source, out var cursor))
        {
            try
            {
                cursor.Reset();
                return cursor;
            }
            catch (InvalidOperationException)
            {
                // The collection changed, possibly without changing its size or key set.
                cache.Remove(source);
            }
        }

        return cache.GetValue(source, static items => items.GetEnumerator());
    }
}
