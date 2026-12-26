using System.Buffers;
using System.Collections;
using System.Text;
using NGql.Core;
using NGql.Core.Abstractions;
using NGql.Core.Caching;
using NGql.Core.Extensions;

namespace NGql.Core.Builders;

internal sealed class QueryTextBuilder
{
    private readonly StringBuilder _stringBuilder;
    
    // Constructor for creating new instances
    private QueryTextBuilder() => _stringBuilder = new StringBuilder();

    private const int IndentSize = 4;
    private const int MaxBuilderCapacity = 256 * 1024; // UTF-16 characters, not bytes

    // Pre-allocated padding strings for common indentation levels to avoid repeated allocations
    private static readonly string[] PaddingCache = new string[20];

    // Singleton comparer — Dictionary<string,FieldDefinition> is unordered, so we sort at render time.
    // Static readonly avoids any per-call allocation; the static lambda is stored as a cached delegate.
    //
    // Array.Sort with a comparer is an unstable introsort, so the primary key (effective name,
    // case-insensitive) alone leaves fields that share an effective key — e.g. a plain `a` and a
    // `b` aliased to `a` — in an order chosen arbitrarily by introsort internals, which can differ
    // across runtimes and .NET versions and breaks the deterministic render guarantee. The Name and
    // Alias tiebreakers (ordinal) turn the comparison into a total order derived purely from each
    // field's own data, so equal effective keys resolve to one well-defined order with no extra
    // allocation and no insertion-index threading. Primary key semantics are unchanged.
    private static readonly Comparison<FieldDefinition> FieldSortComparer =
        static (a, b) =>
        {
            var effectiveNameComparison =
                StringComparer.OrdinalIgnoreCase.Compare(a.Alias ?? a.Name, b.Alias ?? b.Name);
            if (effectiveNameComparison != 0) return effectiveNameComparison;

            var nameComparison = string.CompareOrdinal(a.Name, b.Name);
            if (nameComparison != 0) return nameComparison;

            return string.CompareOrdinal(a.Alias, b.Alias);
        };

    // SHARED thread-local builder pool used by both QueryBlock and QueryDefinition
    // This consolidates the pooling strategy and prevents duplicate ThreadLocal instances
    private static readonly ThreadLocal<Stack<QueryTextBuilder>> SharedBuilderStack =
        new(() => new Stack<QueryTextBuilder>());

    private const int MaxPooledBuilders = 4;

    static QueryTextBuilder()
    {
        for (int i = 0; i < PaddingCache.Length; i++)
        {
            PaddingCache[i] = new string(' ', i * IndentSize);
        }
    }

    /// <summary>
    /// Gets a builder instance from the thread-local pool or creates a new one.
    /// Caller must return the builder via <see cref="ReturnToPool(QueryTextBuilder)"/>.
    /// </summary>
    internal static QueryTextBuilder GetFromPool()
    {
        var stack = SharedBuilderStack.Value!;
        return stack.Count > 0 ? stack.Pop() : new QueryTextBuilder();
    }

    /// <summary>
    /// Returns a builder to the thread-local pool for reuse.
    /// Clears the builder and checks capacity to prevent unbounded memory growth.
    /// </summary>
    internal static void ReturnToPool(QueryTextBuilder builder)
    {
        // Reject before Clear: clearing a multi-chunk builder can allocate a large
        // contiguous buffer that would immediately be discarded.
        if (builder._stringBuilder.Capacity > MaxBuilderCapacity)
        {
            return;
        }

        var stack = SharedBuilderStack.Value!;
        if (stack.Count < MaxPooledBuilders)
        {
            if (stack.Count > 0)
            {
                var retainedCapacity = builder._stringBuilder.Capacity;
                foreach (var pooled in stack) retainedCapacity += pooled._stringBuilder.Capacity;
                if (retainedCapacity > MaxBuilderCapacity)
                {
                    RetainLargestWithinBudget(stack, builder);
                    return;
                }
            }
            builder._stringBuilder.Clear();
            stack.Push(builder);
        }
        // If pool is full, let GC handle it
    }

    // Over budget: keep the largest builders that fit, because those are the costly ones to regrow.
    // Rejecting the incoming builder unconditionally let a small pooled builder block a large one
    // on every nested render. The largest ends on top, where the outermost render rents it.
    private static void RetainLargestWithinBudget(Stack<QueryTextBuilder> stack, QueryTextBuilder incoming)
    {
        // Nested renders of large queries land here on every return, so the scratch array is
        // reused per thread and cleared afterwards to avoid rooting rejected builders.
        var candidates = _retentionScratch ??= new QueryTextBuilder[MaxPooledBuilders];
        var count = stack.Count + 1;
        stack.CopyTo(candidates, 0);
        candidates[count - 1] = incoming;
        candidates.AsSpan(0, count).Sort(LargestCapacityFirst);

        stack.Clear();
        var retainedCapacity = 0;
        var kept = 0;
        for (var i = 0; i < count; i++)
        {
            var capacity = candidates[i]._stringBuilder.Capacity;
            if (retainedCapacity + capacity > MaxBuilderCapacity) continue;
            retainedCapacity += capacity;
            candidates[kept++] = candidates[i];
        }

        for (var i = kept - 1; i >= 0; i--)
        {
            if (ReferenceEquals(candidates[i], incoming)) incoming._stringBuilder.Clear();
            stack.Push(candidates[i]);
        }

        Array.Clear(candidates, 0, count);
    }

    [ThreadStatic]
    private static QueryTextBuilder[]? _retentionScratch;

    private static readonly Comparison<QueryTextBuilder> LargestCapacityFirst =
        static (left, right) => right._stringBuilder.Capacity.CompareTo(left._stringBuilder.Capacity);

    /// <summary>
    /// Gets padding string for the specified indent level, using cache for common levels.
    /// </summary>
    /// <param name="indent">Indentation level</param>
    /// <returns>Padding string</returns>
    private static string GetPadding(int indent)
    {
        var paddingLevel = indent / IndentSize;
        return paddingLevel < PaddingCache.Length
            ? PaddingCache[paddingLevel]
            : new string(' ', indent);
    }

    public string Build(QueryBlock queryBlock, int indent = 0, string? prefix = null)
    {
        BuildBlockCore(queryBlock, indent, prefix);
        return _stringBuilder.ToString();
    }

    public string Build(QueryDefinition queryDefinition)
    {
        BuildDefinitionCore(queryDefinition);
        return _stringBuilder.ToString();
    }

    /// <summary>
    /// Renders <paramref name="queryDefinition"/> into the pooled builder and appends the result
    /// to the caller-supplied <paramref name="target"/> chunk-by-chunk, with no intermediate
    /// string allocation. Shares the exact render machinery used by <see cref="Build(QueryDefinition)"/>.
    /// </summary>
    internal void BuildInto(QueryDefinition queryDefinition, StringBuilder target)
    {
        BuildDefinitionCore(queryDefinition);
        target.Append(_stringBuilder);
    }

    /// <summary>
    /// Renders <paramref name="queryDefinition"/> into the pooled builder and writes the result
    /// to the caller-supplied <paramref name="writer"/> chunk-by-chunk, with no intermediate
    /// string allocation. Shares the exact render machinery used by <see cref="Build(QueryDefinition)"/>.
    /// </summary>
    internal void BuildInto(QueryDefinition queryDefinition, TextWriter writer)
    {
        BuildDefinitionCore(queryDefinition);
        WriteBuilderTo(writer);
    }

    /// <summary>
    /// Renders <paramref name="queryBlock"/> into the pooled builder and appends the result to the
    /// caller-supplied <paramref name="target"/> chunk-by-chunk, with no intermediate string
    /// allocation. Shares the exact render machinery used by <see cref="Build(QueryBlock, int, string?)"/>.
    /// </summary>
    internal void BuildInto(QueryBlock queryBlock, StringBuilder target, string? prefix = null)
    {
        BuildBlockCore(queryBlock, 0, prefix);
        target.Append(_stringBuilder);
    }

    /// <summary>
    /// Renders <paramref name="queryBlock"/> into the pooled builder and writes the result to the
    /// caller-supplied <paramref name="writer"/> chunk-by-chunk, with no intermediate string
    /// allocation. Shares the exact render machinery used by <see cref="Build(QueryBlock, int, string?)"/>.
    /// </summary>
    internal void BuildInto(QueryBlock queryBlock, TextWriter writer, string? prefix = null)
    {
        BuildBlockCore(queryBlock, 0, prefix);
        WriteBuilderTo(writer);
    }

    /// <summary>
    /// Renders <paramref name="queryDefinition"/> into the pooled builder and transcodes the result
    /// to UTF-8 directly into the caller-supplied <paramref name="bufferWriter"/>, with no
    /// intermediate <see cref="string"/> or <c>byte[]</c> allocation. Shares the exact render
    /// machinery used by <see cref="Build(QueryDefinition)"/>.
    /// </summary>
    internal void BuildInto(QueryDefinition queryDefinition, IBufferWriter<byte> bufferWriter)
    {
        BuildDefinitionCore(queryDefinition);
        WriteBuilderToUtf8(bufferWriter);
    }

    /// <summary>
    /// Renders <paramref name="queryBlock"/> into the pooled builder and transcodes the result to
    /// UTF-8 directly into the caller-supplied <paramref name="bufferWriter"/>, with no intermediate
    /// <see cref="string"/> or <c>byte[]</c> allocation. Shares the exact render machinery used by
    /// <see cref="Build(QueryBlock, int, string?)"/>.
    /// </summary>
    internal void BuildInto(QueryBlock queryBlock, IBufferWriter<byte> bufferWriter, string? prefix = null)
    {
        BuildBlockCore(queryBlock, 0, prefix);
        WriteBuilderToUtf8(bufferWriter);
    }

    // Streams the pooled builder's backing chunks straight to the writer — TextWriter.Write(span)
    // (net8+) copies each chunk with no intermediate .ToString() materialization.
    private void WriteBuilderTo(TextWriter writer)
    {
        foreach (var chunk in _stringBuilder.GetChunks())
        {
            writer.Write(chunk.Span);
        }
    }

    // Transcodes the pooled builder's backing chunks to UTF-8 straight into the buffer writer with
    // no intermediate string or byte[]. A single Encoder carries encoder state across chunks: a
    // surrogate PAIR (astral codepoint / emoji) can be split across two GetChunks() boundaries, and
    // a per-chunk stateless Encoding.GetBytes would mis-encode each half as U+FFFD. Convert with the
    // stateful encoder — flushing only on the final chunk — reassembles the pair correctly.
    private void WriteBuilderToUtf8(IBufferWriter<byte> bufferWriter)
    {
        // A StringBuilder always exposes a first chunk, even when it is empty.
        var chunks = _stringBuilder.GetChunks();
        chunks.MoveNext();

        var first = chunks.Current;
        if (!chunks.MoveNext())
        {
            // A writer that hands back less than the requested size (bounded or slab-capped
            // buffers) cannot take the chunk in one call; the encoder loop below fills it in parts.
            var destination = bufferWriter.GetSpan(Encoding.UTF8.GetMaxByteCount(first.Length));
            if (Encoding.UTF8.TryGetBytes(first.Span, destination, out var written))
            {
                bufferWriter.Advance(written);
                return;
            }

            EncodeChunk(Encoding.UTF8.GetEncoder(), first.Span, true, bufferWriter);
            return;
        }

        var encoder = Encoding.UTF8.GetEncoder();

        // GetChunks exposes no count, so track the last chunk by comparing against the total length
        // consumed. Flush must happen exactly once, on the final Convert call, so any trailing
        // high-surrogate left dangling by malformed input is emitted rather than silently swallowed.
        var remaining = _stringBuilder.Length - first.Length;
        EncodeChunk(encoder, first.Span, false, bufferWriter);
        do
        {
            var chars = chunks.Current.Span;
            remaining -= chars.Length;
            var isLast = remaining == 0;
            EncodeChunk(encoder, chars, isLast, bufferWriter);
        } while (chunks.MoveNext());
    }

    private static void EncodeChunk(Encoder encoder, ReadOnlySpan<char> chars, bool flush, IBufferWriter<byte> bufferWriter)
    {
        while (true)
        {
            // Size the destination for the whole remaining slice; GetMaxByteCount(0) is still a
            // positive minimum so an empty final flush chunk gets a valid span.
            var span = bufferWriter.GetSpan(Encoding.UTF8.GetMaxByteCount(chars.Length));
            encoder.Convert(chars, span, flush, out var charsUsed, out var bytesUsed, out var completed);
            bufferWriter.Advance(bytesUsed);
            chars = chars[charsUsed..];

            // completed=false means the destination span filled before the source drained — loop to
            // rent more. Otherwise the chunk is done (a pending surrogate is retained in encoder
            // state for the next chunk when flush=false).
            if (completed && chars.IsEmpty)
            {
                break;
            }
        }
    }

    private void BuildBlockCore(QueryBlock queryBlock, int indent, string? prefix)
    {
        // Clear only at the top-level call; recursive sub-query calls (indent > 0) accumulate.
        if (indent == 0) _stringBuilder.Clear();

        BuildBlock(queryBlock, indent, prefix);
    }

    private void BuildDefinitionCore(QueryDefinition queryDefinition)
    {
        _stringBuilder.Clear();
        _stringBuilder.Append(queryDefinition.OperationType switch
        {
            OperationType.Subscription => "subscription ",
            OperationType.Mutation => "mutation ",
            _ => "query ",
        });

        if (!string.IsNullOrEmpty(queryDefinition.Name))
        {
            _stringBuilder.Append(queryDefinition.Name);
        }

        if (queryDefinition.ActiveVariables is { Count: > 0 } variables)
        {
            _stringBuilder.Append('(');
            string? previousName = null;
            foreach (var variable in variables)
            {
                if (previousName == variable.Name)
                {
                    // Provisional selections may still replace an earlier declaration.
                    if (variables.HasOpenCallback) continue;
                    throw new InvalidOperationException($"Variable '{variable.Name}' has conflicting declared types.");
                }
                if (previousName is not null) _stringBuilder.Append(", ");
                previousName = variable.Name;
                variable.Print(_stringBuilder, variable.Name, true);
            }

            _stringBuilder.Append(')');
        }

        _stringBuilder.AppendLine("{");

        // GraphQL runs root mutations serially in document order. Nested selections still sort.
        BuildFieldDefinitions(queryDefinition.FieldsInternal, IndentSize, queryDefinition.OperationType == OperationType.Mutation);

        _stringBuilder.Append("}");

        if (queryDefinition._namedFragments is { Count: > 0 })
        {
            BuildNamedFragmentDefinitions(queryDefinition._namedFragments);
        }
    }

    /// <summary>
    /// Appends one query block (and, via <see cref="AddFields"/>, its sub-blocks) to the shared
    /// builder without materializing a string. Only the top-level <see cref="Build(QueryBlock, int, string?)"/>
    /// call pays for ToString.
    /// </summary>
    private void BuildBlock(QueryBlock queryBlock, int indent, string? prefix = null)
    {
        var pad = GetPadding(indent);
        var prevPad = pad;

        if (!string.IsNullOrWhiteSpace(queryBlock.Alias) && indent != 0)
        {
            _stringBuilder.Append(pad);
            _stringBuilder.Append(queryBlock.Alias);
            _stringBuilder.Append(':');
            pad = "";
        }

        _stringBuilder.Append(pad);
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            _stringBuilder.Append(prefix).Append(' ');
        }

        _stringBuilder.Append(queryBlock.Name);

        AddArguments(queryBlock, indent == 0);
        indent += IndentSize;

        AddFields(queryBlock, prevPad, indent, prefix == "mutation");
    }

    private void BuildFieldDefinitions(FieldChildren children, int indent)
    {
        // Take ONE snapshot of the concurrent collection. FieldChildren.Count and AsSpan() each do
        // an independent volatile read; reading them separately can tear if a concurrent Append lands
        // between the two, yielding a span longer than the rented count and silently dropping the tail
        // field(s). Rent, copy, render, clear and return all key off this single snapshot's length.
        var span = children.AsSpan();
        var count = span.Length;
        if (count <= 1)
        {
            RenderFields(span, indent);
            return;
        }
        var arr = ArrayPool<FieldDefinition>.Shared.Rent(count);
        try
        {
            span.CopyTo(arr);
            RenderSortedFields(arr, count, indent);
        }
        finally
        {
            Array.Clear(arr, 0, count);
            ArrayPool<FieldDefinition>.Shared.Return(arr, clearArray: false);
        }
    }

    private void BuildFieldDefinitions(Dictionary<string, FieldDefinition> fields, int indent, bool preserveOrder)
    {
        var count = fields.Count;
        if (count == 0) return;
        if (count == 1 || preserveOrder)
        {
            foreach (var field in fields.Values) RenderFields(new ReadOnlySpan<FieldDefinition>(in field), indent);
            return;
        }

        // Dictionary<TKey,TValue> is insertion-ordered, not alphabetical. Copy values to a
        // pooled buffer so RenderSortedFields can sort once and render with a stable order.
        var arr = ArrayPool<FieldDefinition>.Shared.Rent(count);
        try
        {
            int i = 0;
            foreach (var f in fields.Values) arr[i++] = f;
            RenderSortedFields(arr, count, indent);
        }
        finally
        {
            Array.Clear(arr, 0, count);
            ArrayPool<FieldDefinition>.Shared.Return(arr, clearArray: false);
        }
    }

    /// <summary>
    /// Sorts <paramref name="arr"/> in place via <see cref="FieldSortComparer"/> and writes the
    /// rendered fields into <see cref="_stringBuilder"/>. Shared rendering core for both backing
    /// collection types (Dictionary at the root, FieldChildren for nested levels).
    /// </summary>
    private void RenderSortedFields(FieldDefinition[] arr, int count, int indent)
    {
        arr.AsSpan(0, count).Sort(FieldSortComparer);
        RenderFields(arr.AsSpan(0, count), indent);
    }

    private void RenderFields(ReadOnlySpan<FieldDefinition> fields, int indent)
    {
        var padding = GetPadding(indent);

        foreach (var field in fields)
        {
            _stringBuilder.Append(padding);

            if (field.Alias != null)
            {
                _stringBuilder.Append(field.Alias);
                _stringBuilder.Append(':');
            }

            _stringBuilder.Append(field.Name);

            if (field._arguments is { Count: > 0 })
            {
                BuildFieldArguments(field._arguments);
            }

            // Directives render after the name+arguments and before the selection set (or the
            // bare-leaf newline), space-separated, in insertion order — order is user-visible so
            // it is never sorted.
            if (field._directives is { Count: > 0 })
            {
                BuildFieldDirectives(field._directives);
            }

            // A field gets a `{ … }` block when it has child fields, inline fragments, or
            // named-fragment spreads. Plain leaf fields (none of the above) render as a bare
            // name + newline.
            var hasSelections = field._children is { Count: > 0 }
                || field._fragments is { Count: > 0 }
                || field._spreadFragments is { Count: > 0 };

            if (hasSelections)
            {
                _stringBuilder.AppendLine("{");
                BuildSelectionSetBody(field._children, field._fragments, field._spreadFragments, indent + IndentSize);
                _stringBuilder.Append(padding);
                _stringBuilder.AppendLine("}");
            }
            else
            {
                _stringBuilder.AppendLine();
            }
        }
    }

    /// <summary>
    /// Renders one selection-set body — plain fields, then inline fragments, then named-fragment
    /// spreads. Single shared implementation for the three nesting contexts (regular fields,
    /// inline fragments, named-fragment definitions) so the member order and Count guards live
    /// in exactly one place.
    /// </summary>
    private void BuildSelectionSetBody(
        FieldChildren? fields,
        Dictionary<string, InlineFragmentDefinition>? fragments,
        List<string>? spreadFragments,
        int indent)
    {
        if (fields is { Count: > 0 })
        {
            BuildFieldDefinitions(fields, indent);
        }
        if (fragments is { Count: > 0 })
        {
            BuildInlineFragments(fragments, indent);
        }
        if (spreadFragments is { Count: > 0 })
        {
            BuildSpreadFragments(spreadFragments, indent);
        }
    }

    /// <summary>
    /// Renders the inline fragments attached to a field. Each fragment is written as
    /// <c>... on TypeName { … }</c> with its own selection set rendered recursively.
    /// Fragments are sorted alphabetically by type name (case-sensitive — GraphQL type names
    /// are case-sensitive) for deterministic output.
    /// </summary>
    private void BuildInlineFragments(Dictionary<string, InlineFragmentDefinition> fragments, int indent)
    {
        // Snapshot keys AND values into paired pooled buffers and sort them together — keeps
        // the output stable regardless of insertion order without re-looking each fragment up
        // by key after the sort.
        var count = fragments.Count;
        var typeNames = ArrayPool<string>.Shared.Rent(count);
        var definitions = ArrayPool<InlineFragmentDefinition>.Shared.Rent(count);
        try
        {
            int i = 0;
            foreach (var (key, value) in fragments)
            {
                typeNames[i] = key;
                definitions[i] = value;
                i++;
            }
            Array.Sort(typeNames, definitions, 0, count, StringComparer.Ordinal);

            var padding = GetPadding(indent);
            for (int j = 0; j < count; j++)
            {
                var fragment = definitions[j];
                _stringBuilder.Append(padding);
                _stringBuilder.Append("... on ");
                _stringBuilder.Append(fragment.TypeName);

                // Directives render after the type condition and before the selection set, exactly
                // like on a plain field: `... on Admin @include(if:$a){ … }`.
                if (fragment._directives is { Count: > 0 })
                {
                    BuildFieldDirectives(fragment._directives);
                }

                _stringBuilder.AppendLine("{");

                BuildSelectionSetBody(fragment._fields, fragment._fragments, fragment._spreadFragments, indent + IndentSize);

                _stringBuilder.Append(padding);
                _stringBuilder.AppendLine("}");
            }
        }
        finally
        {
            Array.Clear(typeNames, 0, count);
            Array.Clear(definitions, 0, count);
            ArrayPool<string>.Shared.Return(typeNames, clearArray: false);
            ArrayPool<InlineFragmentDefinition>.Shared.Return(definitions, clearArray: false);
        }
    }

    /// <summary>
    /// Renders <c>...Name</c> spreads of named fragments inside a selection set. Order is
    /// preserved as recorded by <c>FieldBuilder.SpreadFragment</c> calls — we don't sort
    /// because spread order can become user-visible once directives (which differ per spread
    /// site) ship in a future release.
    /// </summary>
    private void BuildSpreadFragments(List<string> spreadFragments, int indent)
    {
        var padding = GetPadding(indent);
        for (int i = 0; i < spreadFragments.Count; i++)
        {
            _stringBuilder.Append(padding);
            _stringBuilder.Append("...");
            _stringBuilder.AppendLine(spreadFragments[i]);
        }
    }

    /// <summary>
    /// Renders the operation's named-fragment definitions as <c>fragment Name on Type{ … }</c>
    /// blocks after the operation's closing brace. Fragments are sorted alphabetically by name
    /// (case-sensitive) for deterministic output, consistent with how inline fragments and
    /// fields are sorted elsewhere.
    /// </summary>
    private void BuildNamedFragmentDefinitions(Dictionary<string, NamedFragmentDefinition> fragments)
    {
        var count = fragments.Count;
        var names = ArrayPool<string>.Shared.Rent(count);
        var definitions = ArrayPool<NamedFragmentDefinition>.Shared.Rent(count);
        try
        {
            int i = 0;
            foreach (var (key, value) in fragments)
            {
                names[i] = key;
                definitions[i] = value;
                i++;
            }
            Array.Sort(names, definitions, 0, count, StringComparer.Ordinal);

            for (int j = 0; j < count; j++)
            {
                var fragment = definitions[j];
                // First fragment: operation ended with `}` (no trailing newline) — emit a
                // newline to break onto its own line. Subsequent fragments: previous fragment
                // already ended with `}\n`, so go straight to `fragment` with no extra blank line.
                if (j == 0)
                {
                    _stringBuilder.AppendLine();
                }
                _stringBuilder.Append("fragment ");
                _stringBuilder.Append(fragment.Name);
                _stringBuilder.Append(" on ");
                _stringBuilder.Append(fragment.OnType);
                _stringBuilder.AppendLine("{");

                BuildSelectionSetBody(fragment._fields, fragment._fragments, fragment._spreadFragments, IndentSize);

                _stringBuilder.AppendLine("}");
            }
        }
        finally
        {
            Array.Clear(names, 0, count);
            Array.Clear(definitions, 0, count);
            ArrayPool<string>.Shared.Return(names, clearArray: false);
            ArrayPool<NamedFragmentDefinition>.Shared.Return(definitions, clearArray: false);
        }
    }

    /// <summary>
    /// Renders a field's directives in insertion order: <c> @Name</c>, followed by
    /// <c>(argName:value, …)</c> when the directive has arguments. Argument values reuse the exact
    /// formatter used for field arguments, so <c>if:$x</c> and complex values render identically.
    /// The directive LIST order is never sorted — it is user-visible, exactly like fragment-spread
    /// order. Individual directive ARGUMENTS, however, are stored in a case-insensitive sorted
    /// dictionary (normalized at <see cref="FieldDirective"/> construction, like field arguments),
    /// so their key order here is deterministic rather than caller-insertion order.
    /// </summary>
    private void BuildFieldDirectives(List<FieldDirective> directives)
    {
        for (int i = 0; i < directives.Count; i++)
        {
            var directive = directives[i];
            _stringBuilder.Append(" @");
            _stringBuilder.Append(directive.Name);

            var arguments = directive.Arguments;
            if (arguments is { Count: > 0 })
            {
                _stringBuilder.Append('(');
                bool first = true;
                foreach (var (key, value) in arguments)
                {
                    if (!first)
                    {
                        _stringBuilder.Append(", ");
                    }

                    first = false;
                    _stringBuilder.Append(key);
                    _stringBuilder.Append(':');
                    WriteObject(_stringBuilder, value);
                }

                _stringBuilder.Append(')');
            }
        }
    }

    private void BuildFieldArguments(IReadOnlyDictionary<string, object?> arguments)
    {
        _stringBuilder.Append('(');

        bool first = true;
        foreach (var (key, value) in arguments)
        {
            if (!first)
            {
                _stringBuilder.Append(", ");
            }

            first = false;

            _stringBuilder.Append(key);
            _stringBuilder.Append(':');
            WriteObject(_stringBuilder, value);
        }

        _stringBuilder.Append(')');
    }

    internal static void WriteObject(StringBuilder builder, object? value)
    {
        if (value is null)
        {
            builder.Append("null");
            return;
        }

        if (ValueFormatter.TryAppendPrimitive(value, builder))
            return;

        var valueType = value.GetType();
        if (ExtractKeyValuePairProperties(builder, value, valueType)) return;

        switch (value)
        {
            case IList listValue:
                {
                    Helpers.WriteCollection('[', ']', listValue, builder, WriteObject);
                    break;
                }

            // Arguments are normalized to SortedDictionary<string, object?> (see
            // Helpers.SortArgumentValue), so the common case implements the generic interface.
            // Enumerating it through the generic enumerator writes each key directly and recurses
            // on the value with no boxed KeyValuePair and no reflected PropertyInfo.GetValue —
            // exactly the same {k:v, …} output the non-generic IDictionary path below would emit.
            case IDictionary<string, object?> typedDict:
                {
                    WriteTypedDictionary(builder, typedDict);
                    break;
                }

            case IDictionary dictValue:
                {
                    Helpers.WriteCollection('{', '}', dictValue, builder, WriteObject);
                    break;
                }

            default:
                {
                    WriteObjectReflection(builder, value, valueType);
                    break;
                }
        }
    }

    private static void WriteTypedDictionary(StringBuilder builder, IDictionary<string, object?> dictionary)
    {
        builder.Append('{');
        bool first = true;
        foreach (var kvp in dictionary)
        {
            if (!first) builder.Append(", ");
            first = false;
            builder.Append(kvp.Key);
            builder.Append(':');
            WriteObject(builder, kvp.Value);
        }
        builder.Append('}');
    }

    private static bool ExtractKeyValuePairProperties(StringBuilder builder, object value, Type valueType)
    {
        if (!valueType.IsGenericType || valueType.GetGenericTypeDefinition() != typeof(KeyValuePair<,>))
        {
            return false;
        }

        // KeyValuePair<,> is a sealed BCL struct that always exposes Key and Value properties —
        // GetProperty cannot return null here, so cache the pair without nullable wrapping.
        var (keyProp, valueProp) = TypeMetadataCache.GetKeyValueProperties(valueType);

        builder.Append(keyProp.GetValue(value));
        builder.Append(':');
        WriteObject(builder, valueProp.GetValue(value));
        return true;
    }

    private static void WriteObjectReflection(StringBuilder builder, object value, Type valueType)
    {
        var props = TypeMetadataCache.GetObjectProperties(valueType);
        builder.Append('{');
        bool first = true;
        foreach (var prop in props)
        {
            if (!first) builder.Append(", ");
            first = false;
            builder.Append(prop.Name);
            builder.Append(':');
            WriteObject(builder, prop.GetValue(value));
        }
        builder.Append('}');
    }

    // Stable sort key for QueryBlock field lists: effective name first, original index as the
    // tiebreaker so equal names keep insertion order (matching LINQ OrderBy's stability).
    private static readonly Comparison<(string Key, int Index, object Item)> BlockFieldComparer =
        static (a, b) =>
        {
            var nameComparison = StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key);
            return nameComparison != 0 ? nameComparison : a.Index.CompareTo(b.Index);
        };

    private void AddFields(QueryBlock queryBlock, string prevPad, int indent, bool preserveOrder)
    {
        if (queryBlock.IsEmpty)
        {
            return;
        }

        _stringBuilder.AppendLine("{");
        var padding = GetPadding(indent);

        // Sort fields by their effective name into a pooled buffer. QueryBlock.HandleAddField
        // rejects everything except string and QueryBlock at insert time, so a single ternary
        // covers every reachable case without a switch default.
        var fields = queryBlock.FieldsList;
        var count = fields.Count;
        var entries = ArrayPool<(string Key, int Index, object Item)>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var field = fields[i];
                var key = field is QueryBlock block ? (block.Alias ?? block.Name) : (string)field;
                entries[i] = (key, i, field);
            }

            if (!preserveOrder) entries.AsSpan(0, count).Sort(BlockFieldComparer);

            for (int i = 0; i < count; i++)
            {
                switch (entries[i].Item)
                {
                    case string strValue:
                        _stringBuilder.Append(padding);
                        _stringBuilder.AppendLine(strValue);
                        break;
                    case QueryBlock subQuery:
                        BuildBlock(subQuery, indent);
                        _stringBuilder.AppendLine();
                        break;
                }
            }
        }
        finally
        {
            Array.Clear(entries, 0, count);
            ArrayPool<(string Key, int Index, object Item)>.Shared.Return(entries, clearArray: false);
        }

        _stringBuilder.Append(prevPad);
        _stringBuilder.Append('}');
    }

    private void AddArguments(QueryBlock queryBlock, bool isRootElement)
    {
        if (queryBlock.Arguments.Count == 0 && (!isRootElement || queryBlock.Variables.Count == 0))
        {
            return;
        }

        _stringBuilder.Append('(');
        if ((!isRootElement || queryBlock.Variables.Count == 0) && queryBlock.TryGetSingleArgument(out var singleKey, out var singleValue))
        {
            AppendArgument(singleKey, singleValue, isRootElement);
            _stringBuilder.Append(')');
            return;
        }

        if (isRootElement && queryBlock.Arguments.Count == 0 && queryBlock.Variables.Count == 1)
        {
            var variable = queryBlock.VariablesInternal.Min;
            variable.Print(_stringBuilder, variable.Name, true);
            _stringBuilder.Append(')');
            return;
        }

        var explicitCount = queryBlock.Arguments.Count;
        var count = explicitCount + (isRootElement ? queryBlock.Variables.Count : 0);
        var entries = ArrayPool<ArgumentEntry>.Shared.Rent(count);
        try
        {
            var index = 0;
            // An empty SortedDictionary still allocates its traversal stack when enumerated.
            if (explicitCount > 0)
            {
                foreach (var (key, value) in queryBlock.ArgumentsInternal)
                {
                    var renderedKey = isRootElement && value is Variable variable ? variable.Name : key;
                    entries[index] = new ArgumentEntry(renderedKey, value, index);
                    index++;
                }
            }

            if (isRootElement && count > explicitCount)
            {
                foreach (var variable in queryBlock.VariablesInternal)
                {
                    entries[index] = new ArgumentEntry(variable.Name, variable, index);
                    index++;
                }
            }

            entries.AsSpan(0, count).Sort(ArgumentEntryComparer);
            var i = 0;
            while (i < count)
            {
                if (i != 0) _stringBuilder.Append(", ");
                var entry = entries[i++];
                while (i < count && string.Equals(entry.Key, entries[i].Key, StringComparison.Ordinal))
                {
                    var next = entries[i++];
                    if (next.Order < explicitCount || entry.Value is not Variable) entry = next;
                }
                AppendArgument(entry.Key, entry.Value, isRootElement);
            }
        }
        finally
        {
            Array.Clear(entries, 0, count);
            ArrayPool<ArgumentEntry>.Shared.Return(entries, clearArray: false);
        }

        _stringBuilder.Append(')');
    }

    private readonly record struct ArgumentEntry(string Key, object Value, int Order);

    private static readonly Comparison<ArgumentEntry> ArgumentEntryComparer =
        static (left, right) =>
        {
            var keyComparison = string.CompareOrdinal(left.Key, right.Key);
            return keyComparison != 0 ? keyComparison : left.Order.CompareTo(right.Order);
        };

    private void AppendArgument(string key, object value, bool isRootElement)
    {
        if (value is Variable variable)
        {
            variable.Print(_stringBuilder, key, isRootElement);
            return;
        }

        _stringBuilder.Append(key);
        _stringBuilder.Append(':');
        WriteObject(_stringBuilder, value);
    }
}
