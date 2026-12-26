using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using NGql.Core.Abstractions;

namespace NGql.Core.Features;

/// <summary>
/// Hashes a compact, unambiguous encoding of the query model. Absent collections are skipped,
/// and every value that is not a plain JSON scalar is tagged with its kind.
/// </summary>
internal static class QueryHasher
{
    private const int MaxRetainedCapacity = 256 * 1024;

    [ThreadStatic] private static Encoder? _cached;

    internal static byte[] Hash(QueryDefinition query)
    {
        // Taken rather than borrowed: serializing a metadata object may hash another query.
        var encoder = _cached ?? new Encoder();
        _cached = null;

        WriteQuery(encoder.Writer, query);
        encoder.Writer.Flush();
        var hash = SHA256.HashData(encoder.Buffer.WrittenSpan);

        if (encoder.Buffer.Capacity <= MaxRetainedCapacity)
        {
            encoder.Buffer.ResetWrittenCount();
            encoder.Writer.Reset();
            _cached = encoder;
        }

        return hash;
    }

    private static void WriteQuery(Utf8JsonWriter writer, QueryDefinition query)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue((int)query.OperationType);
        writer.WriteNumberValue((int)query.MergingStrategy);
        writer.WriteStringValue(query.Name);
        writer.WriteStringValue(query.Description);

        writer.WriteStartArray();
        if (query._fields is { } fields)
        {
            foreach (var field in fields.Values) WriteField(writer, field);
        }
        writer.WriteEndArray();

        writer.WriteStartArray();
        if (query.ActiveVariables is { } variables)
        {
            foreach (var variable in variables) WriteValue(writer, variable);
        }
        writer.WriteEndArray();

        writer.WriteStartArray();
        if (query._namedFragments is { } namedFragments)
        {
            foreach (var fragment in namedFragments.Values)
            {
                writer.WriteStartObject();
                writer.WriteString("n", fragment.Name);
                writer.WriteString("on", fragment.OnType);
                WriteSelections(writer, fragment._fields, fragment._fragments, fragment._spreadFragments);
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();

        WriteValue(writer, query._metadata is { Count: > 0 } metadata ? metadata : null);
        writer.WriteEndArray();
    }

    private static void WriteField(Utf8JsonWriter writer, FieldDefinition field)
    {
        writer.WriteStartObject();
        writer.WriteString("n", field.Name);
        if (field._type is { } type) writer.WriteString("t", type);
        if (field._alias is { } alias) writer.WriteString("a", alias);
        if (field._arguments is { Count: > 0 } arguments) WriteProperty(writer, "g", arguments);
        WriteSelections(writer, field._children, field._fragments, field._spreadFragments);
        WriteDirectives(writer, field._directives);
        if (field._metadata is { Count: > 0 } metadata) WriteProperty(writer, "m", metadata);
        writer.WriteEndObject();
    }

    private static void WriteSelections(Utf8JsonWriter writer, FieldChildren? fields,
        Dictionary<string, InlineFragmentDefinition>? fragments, List<string>? spreads)
    {
        if (fields is { Count: > 0 })
        {
            writer.WriteStartArray("f");
            foreach (var child in fields.AsSpan()) WriteField(writer, child);
            writer.WriteEndArray();
        }

        if (fragments is { Count: > 0 })
        {
            writer.WriteStartArray("i");
            foreach (var fragment in fragments.Values)
            {
                writer.WriteStartObject();
                writer.WriteString("on", fragment.TypeName);
                WriteSelections(writer, fragment._fields, fragment._fragments, fragment._spreadFragments);
                WriteDirectives(writer, fragment._directives);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (spreads is { Count: > 0 })
        {
            writer.WriteStartArray("s");
            foreach (var spread in spreads) writer.WriteStringValue(spread);
            writer.WriteEndArray();
        }
    }

    private static void WriteDirectives(Utf8JsonWriter writer, List<FieldDirective>? directives)
    {
        if (directives is not { Count: > 0 }) return;

        writer.WriteStartArray("d");
        foreach (var directive in directives)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(directive.Name);
            WriteValue(writer, directive.Arguments);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }

    private static void WriteProperty(Utf8JsonWriter writer, string name, object value)
    {
        writer.WritePropertyName(name);
        WriteValue(writer, value);
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); return;
            case string text: writer.WriteStringValue(text); return;
            case bool flag: writer.WriteBooleanValue(flag); return;
            case int number: writer.WriteNumberValue(number); return;
            case long number: writer.WriteNumberValue(number); return;
            case decimal number: writer.WriteNumberValue(number); return;
            case double number when double.IsFinite(number): writer.WriteNumberValue(number); return;
        }

        writer.WriteStartArray();
        switch (value)
        {
            case Variable variable:
                writer.WriteStringValue("var");
                writer.WriteStringValue(variable.Name);
                writer.WriteStringValue(variable.Type);
                break;
            case EnumValue enumValue:
                writer.WriteStringValue("enum");
                writer.WriteStringValue(enumValue.Value);
                break;
            case Type type:
                writer.WriteStringValue("type");
                writer.WriteStringValue(type.AssemblyQualifiedName ?? type.ToString());
                break;
            case IDictionary dictionary:
                writer.WriteStringValue("map");
                foreach (DictionaryEntry entry in dictionary)
                {
                    writer.WriteStringValue(Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                    WriteValue(writer, entry.Value);
                }
                break;
            case IEnumerable items:
                writer.WriteStringValue("list");
                foreach (var item in items) WriteValue(writer, item);
                break;
            case IFormattable formattable:
                writer.WriteStringValue(value.GetType().FullName);
                writer.WriteStringValue(formattable.ToString(value is DateTime or DateTimeOffset or TimeOnly ? "O" : null, CultureInfo.InvariantCulture));
                break;
            default:
                writer.WriteStringValue(value.GetType().FullName);
                JsonSerializer.Serialize(writer, value, value.GetType());
                break;
        }
        writer.WriteEndArray();
    }

    private sealed class Encoder
    {
        internal Encoder() => Writer = new Utf8JsonWriter(Buffer);

        internal ArrayBufferWriter<byte> Buffer { get; } = new(1024);

        internal Utf8JsonWriter Writer { get; }
    }
}
