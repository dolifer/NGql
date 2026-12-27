using System.Runtime.CompilerServices;
using NGql.Core.Abstractions;
using NGql.Core.Extensions;
using NGql.Core.Pooling;

namespace NGql.Core.Builders;

/// <summary>
/// Factory class for creating and processing FieldDefinition instances.
/// Handles complex field creation logic, including dotted paths, type parsing, and field merging.
/// </summary>
internal static class FieldFactory
{
    /// <summary>
    /// Gets or adds a field to the collection, handling all field path complexities.
    /// This overload operates on the root-level <see cref="QueryDefinition.Fields"/> dictionary.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FieldDefinition GetOrAddField(Dictionary<string, FieldDefinition> fieldDefinitions, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> type, IDictionary<string, object?>? arguments, string? parentPath = null, Dictionary<string, object?>? metadata = null, OperationType operationType = OperationType.Query)
    {
        var fieldType = type.IsEmpty ? Constants.DefaultFieldTypeSpan : type;

        // A path insertion must be atomic for callers sharing this root dictionary.
        // FieldChildren protects individual writes, but not lazy child creation or the
        // lookup followed by an append. Independent dictionaries can still run in parallel.
        lock (fieldDefinitions)
        {
            if (operationType == OperationType.Mutation && fieldDefinitions.Count > 0)
            {
                var trimmed = Helpers.ParseFieldTypeFromPath(fieldPath, type, out _);
                ExtractNextSegment(trimmed, out var root, out _);
                if (!root.HasAlias)
                    EnsureMutationKeyIsFree(fieldDefinitions, root.Name, root.Name);
            }

            if (fieldPath.IsSimpleField())
                return fieldDefinitions.GetOrAddSimpleField(fieldPath, fieldType, arguments, parentPath, metadata);

            if (fieldPath.IsDottedField())
                return GetOrAddDottedField(fieldDefinitions, fieldPath, fieldType, arguments, parentPath, metadata);

            return GetOrAddComplexField(fieldDefinitions, fieldPath, fieldType, arguments, metadata, operationType);
        }
    }

    /// <summary>
    /// Gets or adds a field as a child of the given parent node, handling all field path complexities.
    /// This overload is for per-node child access (not root-level dictionary access).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FieldDefinition GetOrAddField(FieldDefinition parent, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> type, IDictionary<string, object?>? arguments, string? parentPath = null, Dictionary<string, object?>? metadata = null)
    {
        var fieldType = type.IsEmpty ? Constants.DefaultFieldTypeSpan : type;
        var children = parent._children ??= new FieldChildren();

        // parent's memoized deep fingerprint (if any) summarizes its entire subtree, including
        // whatever descendant fieldPath resolves to. Only an argument-bearing call can change the
        // merge-relevant subtree, so only those need to invalidate — but they must invalidate here,
        // at the single choke point every simple/dotted/complex descendant mutation funnels through,
        // since parent itself is never revisited by the per-segment walks below.
        if (arguments is { Count: > 0 })
        {
            parent.ClearMergeMemo();
        }

        // FAST PATH: Simple field name
        if (fieldPath.IsSimpleField())
        {
            return children.GetOrAddSimpleField(fieldPath, fieldType, arguments, parentPath, metadata);
        }

        // MEDIUM PATH: Dotted field
        if (fieldPath.IsDottedField())
        {
            return GetOrAddDottedField(parent, fieldPath, fieldType, arguments, parentPath, metadata);
        }

        // SLOW PATH: Complex field processing
        return GetOrAddComplexField(parent, fieldPath, fieldType, arguments, parentPath, metadata);
    }

    /// <summary>
    /// Gets or adds a dotted field (contains dots for nested access) — root-level variant.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static FieldDefinition GetOrAddDottedField(Dictionary<string, FieldDefinition> fieldDefinitions, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, string? parentPath, Dictionary<string, object?>? metadata)
    {
        var hasNoArguments = arguments == null;
        var hasNoMetadata = metadata == null;

        // FAST PATH: No arguments/metadata - use optimized processing
        if (hasNoArguments && hasNoMetadata)
        {
            return ProcessDottedFieldFastPath(fieldDefinitions, fieldPath, fieldType);
        }

        // SLOW PATH: With arguments/metadata
        return ProcessDottedFieldWithMetadata(fieldDefinitions, fieldPath, fieldType, arguments, parentPath, metadata);
    }

    /// <summary>
    /// Gets or adds a dotted field (contains dots for nested access) — per-node variant.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static FieldDefinition GetOrAddDottedField(FieldDefinition rootParent, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, string? parentPath, Dictionary<string, object?>? metadata)
    {
        var hasNoArguments = arguments == null;
        var hasNoMetadata = metadata == null;

        if (hasNoArguments && hasNoMetadata)
        {
            return ProcessDottedFieldFastPath(rootParent, fieldPath, fieldType);
        }

        return ProcessDottedFieldWithMetadata(rootParent, fieldPath, fieldType, arguments, parentPath, metadata);
    }

    /// <summary>
    /// Processes dotted fields without arguments or metadata for optimal performance — root-level variant.
    /// The first segment uses the root dictionary; subsequent segments use <see cref="FieldDefinition._children"/>.
    /// </summary>
    // Callers reach here only via IsDottedField() which guarantees fieldPath contains '.',
    // so the loop runs at least twice and parentField is non-null on exit.
    private static FieldDefinition ProcessDottedFieldFastPath(Dictionary<string, FieldDefinition> rootFields, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType)
    {
        FieldDefinition? parentField = null;
        var pathStart = 0;

        while (pathStart < fieldPath.Length)
        {
            ExtractDottedSegment(fieldPath, pathStart, out var spanSegment, out var nextStart);
            if (spanSegment.Name.IsWhiteSpace())
            {
                pathStart = nextStart;
                continue;
            }
            parentField = parentField is null
                ? GetOrCreateRootSegment(rootFields, spanSegment, fieldPath, pathStart, fieldType)
                : GetOrCreateChildSegment(parentField, spanSegment, fieldPath, pathStart, fieldType);
            pathStart = nextStart;
        }

        // A dotted path made up entirely of empty/whitespace segments (e.g. "." or "..") yields
        // no field. Reject it rather than dereferencing a null result.
        return parentField ?? throw EmptyDottedPath();
    }

    /// <summary>
    /// Processes dotted fields without arguments or metadata — per-node variant.
    /// All segments use <see cref="FieldDefinition._children"/>.
    /// </summary>
    private static FieldDefinition ProcessDottedFieldFastPath(FieldDefinition rootParent, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType)
    {
        var currentParent = rootParent;
        var pathStart = 0;

        while (pathStart < fieldPath.Length)
        {
            ExtractDottedSegment(fieldPath, pathStart, out var spanSegment, out var nextStart);
            if (spanSegment.Name.IsWhiteSpace())
            {
                pathStart = nextStart;
                continue;
            }
            currentParent = GetOrCreateChildSegment(currentParent, spanSegment, fieldPath, pathStart, fieldType);
            pathStart = nextStart;
        }

        return currentParent;
    }

    private static FieldDefinition GetOrCreateRootSegment(Dictionary<string, FieldDefinition> rootFields, SpanSegment spanSegment, ReadOnlySpan<char> fieldPath, int pathStart, ReadOnlySpan<char> fieldType)
    {
        if (!TryGetRootFieldBySpan(rootFields, spanSegment.Name, out var field, out var segmentName))
        {
            field = CreateDottedFieldSegment(spanSegment.Name, fieldPath, pathStart + spanSegment.Name.Length, spanSegment.IsLastFragment, fieldType);
            rootFields[segmentName] = field;
            return field;
        }
        PromoteToObjectIfNeeded(field, spanSegment.IsLastFragment);
        return field;
    }

    /// <summary>
    /// Probes <paramref name="rootFields"/> by
    /// span without allocating on .NET 9+, via
    /// <c>Dictionary&lt;TKey,TValue&gt;.GetAlternateLookup&lt;ReadOnlySpan&lt;char&gt;&gt;()</c>. On a
    /// miss (or on net8.0, where the alternate-lookup API does not exist), materializes
    /// <paramref name="name"/> exactly once and hands it back via <paramref name="key"/> so the
    /// caller's subsequent write on the not-found path reuses it instead of calling
    /// <see cref="ReadOnlySpan{T}.ToString"/> again.
    /// </summary>
    private static bool TryGetRootFieldBySpan(Dictionary<string, FieldDefinition> rootFields, ReadOnlySpan<char> name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FieldDefinition? field, out string key)
    {
#if NET9_0_OR_GREATER
        if (rootFields.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var storedKey, out field))
        {
            key = storedKey;
            return true;
        }
        key = name.ToString();
        return false;
#else
        key = name.ToString();
        return rootFields.TryGetValue(key, out field);
#endif
    }

    private static FieldDefinition GetOrCreateChildSegment(FieldDefinition parentField, SpanSegment spanSegment, ReadOnlySpan<char> fieldPath, int pathStart, ReadOnlySpan<char> fieldType)
    {
        var children = parentField._children ??= new FieldChildren();
        if (!children.TryGetValue(spanSegment.Name, out var field) || field is null)
        {
            field = CreateDottedFieldSegment(spanSegment.Name, fieldPath, pathStart + spanSegment.Name.Length, spanSegment.IsLastFragment, fieldType);
            children.Append(field);
            return field;
        }
        PromoteToObjectIfNeeded(field, spanSegment.IsLastFragment);
        return field;
    }

    private static void PromoteToObjectIfNeeded(FieldDefinition field, bool isLastFragment)
    {
        if (!isLastFragment && field.ShouldConvertToObjectType())
        {
            field._type = Constants.ObjectFieldType;
        }
    }

    /// <summary>
    /// Processes dotted fields with arguments and metadata — root-level variant.
    /// </summary>
    private static FieldDefinition ProcessDottedFieldWithMetadata(Dictionary<string, FieldDefinition> fieldDefinitions, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, string? parentPath, Dictionary<string, object?>? metadata)
    {
        var parentPathSpan = parentPath.AsSpan();
        
        // Use stack allocation for small paths, pooled resources for larger ones
        var estimatedPathLength = parentPathSpan.Length + fieldPath.Length + 10; // Extra space for dots
        
        if (estimatedPathLength <= 512)
        {
            Span<char> pathBuffer = stackalloc char[512];
            var pathBuilder = new SpanPathBuilder(pathBuffer);

            if (!parentPathSpan.IsEmpty)
            {
                pathBuilder.Append(parentPathSpan);
            }

            return ProcessDottedFieldSegments(fieldDefinitions, fieldPath, fieldType, arguments, metadata, ref pathBuilder);
        }
        else
        {
            // Use pooled resources for very long paths
            using var pooledArray = CharArrayPool.GetPooled(estimatedPathLength);
            var pathBuilder = new SpanPathBuilder(pooledArray.AsSpan());

            if (!parentPathSpan.IsEmpty)
            {
                pathBuilder.Append(parentPathSpan);
            }

            return ProcessDottedFieldSegments(fieldDefinitions, fieldPath, fieldType, arguments, metadata, ref pathBuilder);
        }
    }

    /// <summary>
    /// Processes dotted fields with arguments and metadata — per-node variant.
    /// </summary>
    private static FieldDefinition ProcessDottedFieldWithMetadata(FieldDefinition rootParent, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, string? parentPath, Dictionary<string, object?>? metadata)
    {
        var parentPathSpan = parentPath.AsSpan();
        var estimatedPathLength = parentPathSpan.Length + fieldPath.Length + 10;

        if (estimatedPathLength <= 512)
        {
            Span<char> pathBuffer = stackalloc char[512];
            var pathBuilder = new SpanPathBuilder(pathBuffer);
            if (!parentPathSpan.IsEmpty) pathBuilder.Append(parentPathSpan);
            return ProcessDottedFieldSegments(rootParent, fieldPath, fieldType, arguments, metadata, ref pathBuilder);
        }
        else
        {
            using var pooledArray = CharArrayPool.GetPooled(estimatedPathLength);
            var pathBuilder = new SpanPathBuilder(pooledArray.AsSpan());
            if (!parentPathSpan.IsEmpty) pathBuilder.Append(parentPathSpan);
            return ProcessDottedFieldSegments(rootParent, fieldPath, fieldType, arguments, metadata, ref pathBuilder);
        }
    }

    /// <summary>
    /// Processes individual segments of a dotted field path — root-level variant.
    /// </summary>
    // Callers reach here only via IsDottedField() which guarantees fieldPath contains '.', so the
    // loop runs at least once and result is non-null on exit.
    private static FieldDefinition ProcessDottedFieldSegments(Dictionary<string, FieldDefinition> rootFields, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, ref SpanPathBuilder pathBuilder)
    {
        FieldDefinition? parentField = null;
        FieldDefinition? result = null;

        while (fieldPath.Length > 0)
        {
            ExtractDottedSegmentWithPath(fieldPath, out var spanSegment, out var remainingPath);

            if (spanSegment.Name.IsWhiteSpace())
            {
                fieldPath = remainingPath;
                continue;
            }

            pathBuilder.Append(spanSegment.Name);

            if (parentField == null)
            {
                // Root level — use the root Dictionary.
                result = ProcessDottedSegment(rootFields, spanSegment.Name, spanSegment.IsLastFragment, fieldType, arguments, metadata, pathBuilder.AsSpan());
            }
            else
            {
                // Nested level — use FieldChildren. parentField is an ancestor of whatever this
                // segment (or a later one) mutates, so its memoized fingerprint must not survive
                // an argument-bearing walk past it.
                if (arguments is { Count: > 0 })
                {
                    parentField.ClearMergeMemo();
                }
                var children = parentField._children ??= new FieldChildren();
                result = ProcessDottedSegment(children, spanSegment.Name, spanSegment.IsLastFragment, fieldType, arguments, metadata, pathBuilder.AsSpan());
            }

            parentField = result;
            fieldPath = remainingPath;
        }

        return result ?? throw EmptyDottedPath();
    }

    /// <summary>
    /// Processes individual segments of a dotted field path — per-node variant.
    /// </summary>
    private static FieldDefinition ProcessDottedFieldSegments(FieldDefinition rootParent, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, ref SpanPathBuilder pathBuilder)
    {
        var currentParent = rootParent;
        FieldDefinition? result = null;

        while (fieldPath.Length > 0)
        {
            ExtractDottedSegmentWithPath(fieldPath, out var spanSegment, out var remainingPath);

            if (spanSegment.Name.IsWhiteSpace())
            {
                fieldPath = remainingPath;
                continue;
            }

            pathBuilder.Append(spanSegment.Name);
            // currentParent is an ancestor of whatever this segment (or a later one) mutates —
            // see the root-level variant above for the full invalidation rationale.
            if (arguments is { Count: > 0 })
            {
                currentParent.ClearMergeMemo();
            }
            var children = currentParent._children ??= new FieldChildren();
            result = ProcessDottedSegment(children, spanSegment.Name, spanSegment.IsLastFragment, fieldType, arguments, metadata, pathBuilder.AsSpan());
            currentParent = result;
            fieldPath = remainingPath;
        }

        // Matches the per-node fast-path variant: an all-empty dotted path leaves the parent
        // unchanged rather than throwing.
        return result ?? rootParent;
    }

    /// <summary>
    /// Creates an exception for a dotted path that contains no non-empty segments.
    /// Mirrors the null/empty guard used at the public AddField boundary.
    /// </summary>
    private static ArgumentException EmptyDottedPath()
        => new("Field cannot be null or empty");

    /// <summary>
    /// Creates a field segment for dotted field processing.
    /// </summary>
    private static FieldDefinition CreateDottedFieldSegment(ReadOnlySpan<char> segment, ReadOnlySpan<char> fullPath, int segmentEnd, bool isLastSegment, ReadOnlySpan<char> fieldType)
    {
        var segmentType = isLastSegment ? fieldType : Constants.ObjectFieldTypeSpan;
        var segmentPath = fullPath.Slice(0, segmentEnd);
        
        return Helpers.CreateFieldDefinition(segment, segmentType, ReadOnlySpan<char>.Empty, null, segmentPath, null);
    }

    /// <summary>
    /// Processes a single dotted segment with arguments and metadata — root-Dict variant.
    /// </summary>
    private static FieldDefinition ProcessDottedSegment(Dictionary<string, FieldDefinition> currentFields, ReadOnlySpan<char> segment, bool isLastSegment, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, ReadOnlySpan<char> segmentPath)
    {
        if (!currentFields.TryGetValue(segment, out var field))
        {
            field = CreateDottedSegmentField(segment, isLastSegment, fieldType, arguments, metadata, segmentPath);
            currentFields.SetValue(segment, field);
            return field;
        }

        // This Dictionary variant only processes the FIRST segment of dotted paths, so isLastSegment
        // is necessarily false (single-segment paths route through GetOrAddSimpleField instead).
        var existing = field!;
        if (existing.ShouldConvertToObjectType())
        {
            existing = existing with { Type = Constants.ObjectFieldType };
            currentFields.SetValue(segment, existing);
        }
        return existing;
    }

    /// <summary>
    /// Processes a single dotted segment with arguments and metadata — FieldChildren variant.
    /// </summary>
    private static FieldDefinition ProcessDottedSegment(FieldChildren children, ReadOnlySpan<char> segment, bool isLastSegment, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, ReadOnlySpan<char> segmentPath)
    {
        if (!children.TryGetValue(segment, out var field))
        {
            field = CreateDottedSegmentField(segment, isLastSegment, fieldType, arguments, metadata, segmentPath);
            children.Append(field);
            return field;
        }

        if (!isLastSegment) return PromoteIntermediateChildToObject(field);
        // FieldBuilder normalizes empty argument dictionaries to null upstream, so a
        // non-null `arguments` here always has Count > 0.
        return arguments is null ? field : MergeArgumentsIntoExistingChild(children, segment, field, arguments);
    }

    // ProcessDottedFieldFastPath handles the args-null case before reaching here, and
    // FieldBuilder.Create normalizes empty argument dictionaries to null upstream — so by
    // the time we get here arguments is always a non-null dictionary with Count > 0.
    private static FieldDefinition MergeArgumentsIntoExistingChild(FieldChildren children, ReadOnlySpan<char> segment, FieldDefinition existing, IDictionary<string, object?> arguments)
    {
        var merged = existing.MergeFieldArguments(arguments);
        children.Set(segment, merged);
        return merged;
    }

    private static FieldDefinition PromoteIntermediateChildToObject(FieldDefinition existing)
    {
        if (existing.ShouldConvertToObjectType())
        {
            existing._type = Constants.ObjectFieldType;
        }
        return existing;
    }

    private static FieldDefinition CreateDottedSegmentField(ReadOnlySpan<char> segment, bool isLastSegment, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, ReadOnlySpan<char> segmentPath)
    {
        var segmentArgs = isLastSegment ? arguments : null;
        var segmentType = isLastSegment ? fieldType : Constants.ObjectFieldTypeSpan;
        var segmentMetadata = isLastSegment ? metadata : null;
        return Helpers.CreateFieldDefinition(segment, segmentType, ReadOnlySpan<char>.Empty, segmentArgs, segmentPath, segmentMetadata);
    }

    /// <summary>
    /// Gets or adds a complex field with type parsing and alias handling — root-level variant.
    /// Only root mutation fields use alias-aware routing for intermediate segments.
    /// </summary>
    // AddFieldCore rejects null/whitespace fieldPath at the public-API boundary, so by the time
    // we reach here at least one non-whitespace segment exists and result is non-null on exit.
    private static FieldDefinition GetOrAddComplexField(Dictionary<string, FieldDefinition> fieldDefinitions, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, OperationType operationType)
    {
        // Type/alias parsing only ever shrinks the accumulated path, so fieldPath length plus slack
        // for separators is a safe upper bound. Mirror the dotted path: stackalloc for the common
        // short case, pooled fallback for long paths so we never overflow SpanPathBuilder.
        var estimatedPathLength = fieldPath.Length + 10;

        if (estimatedPathLength <= 512)
        {
            Span<char> pathBuffer = stackalloc char[512];
            var pathBuilder = new SpanPathBuilder(pathBuffer);
            return ProcessComplexFieldSegments(fieldDefinitions, fieldPath, fieldType, arguments, metadata, ref pathBuilder, operationType);
        }
        else
        {
            using var pooledArray = CharArrayPool.GetPooled(estimatedPathLength);
            var pathBuilder = new SpanPathBuilder(pooledArray.AsSpan());
            return ProcessComplexFieldSegments(fieldDefinitions, fieldPath, fieldType, arguments, metadata, ref pathBuilder, operationType);
        }
    }

    /// <summary>
    /// Gets or adds a complex field with type parsing and alias handling — per-node variant.
    /// </summary>
    private static FieldDefinition GetOrAddComplexField(FieldDefinition rootParent, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, string? parentPath, Dictionary<string, object?>? metadata)
    {
        var parentPathSpan = parentPath.AsSpan();

        // Type/alias parsing only shrinks the segment path, so parent + fieldPath + slack is a safe
        // upper bound. Mirror the dotted path: stackalloc for short paths, pooled fallback for long
        // ones so we never overflow SpanPathBuilder.
        var estimatedPathLength = parentPathSpan.Length + fieldPath.Length + 10;

        if (estimatedPathLength <= 512)
        {
            Span<char> pathBuffer = stackalloc char[512];
            var pathBuilder = new SpanPathBuilder(pathBuffer);
            if (!parentPathSpan.IsEmpty) pathBuilder.Append(parentPathSpan);
            return ProcessComplexFieldSegments(rootParent, fieldPath, fieldType, arguments, metadata, ref pathBuilder);
        }
        else
        {
            using var pooledArray = CharArrayPool.GetPooled(estimatedPathLength);
            var pathBuilder = new SpanPathBuilder(pooledArray.AsSpan());
            if (!parentPathSpan.IsEmpty) pathBuilder.Append(parentPathSpan);
            return ProcessComplexFieldSegments(rootParent, fieldPath, fieldType, arguments, metadata, ref pathBuilder);
        }
    }

    // A query's first alias remains addressable by name. Additional explicit aliases are
    // separate selections. Mutations always use the response key, including the first write.
    internal static bool UseAliasAsRootKey(Dictionary<string, FieldDefinition> roots, OperationType operation,
        ReadOnlySpan<char> name, ReadOnlySpan<char> alias)
        => operation == OperationType.Mutation ||
           // A projected or merged operation may hold this alias without a name-keyed primary.
           // Callers have already rejected an alias that belongs to a different field.
           (TryGetRootFieldBySpan(roots, alias, out var aliased, out _) && alias.SequenceEqual(aliased._alias)) ||
           (TryGetRootFieldBySpan(roots, name, out var first, out _) && first._alias is not null &&
            !alias.SequenceEqual(first._alias));

    // Query aliases can live under their field name, so a dictionary probe alone misses
    // the first alias. Mutation roots are always indexed by exact response key.
    internal static void EnsureAliasIsFree(Dictionary<string, FieldDefinition> roots, ReadOnlySpan<char> name,
        ReadOnlySpan<char> alias, OperationType operation)
    {
        if (operation == OperationType.Mutation)
        {
            EnsureMutationKeyIsFree(roots, name, alias);
            return;
        }

        // A secondary alias also needs its own storage key. A primary alias can use
        // a released response key because the field itself is stored by name.
        if (TryGetRootFieldBySpan(roots, alias, out var stored, out _) &&
            alias.SequenceEqual(stored.Name) && !name.Equals(stored.Name, StringComparison.OrdinalIgnoreCase) &&
            UseAliasAsRootKey(roots, operation, name, alias))
            throw ResponseKeyConflict(alias, stored.Name);

        foreach (var owner in roots.Values)
        {
            if (alias.SequenceEqual(owner._effectiveName) && !name.Equals(owner.Name, StringComparison.OrdinalIgnoreCase))
                throw ResponseKeyConflict(alias, owner.Name);
        }
    }

    private static void EnsureMutationKeyIsFree(Dictionary<string, FieldDefinition> roots, ReadOnlySpan<char> name,
        ReadOnlySpan<char> key)
    {
        if (TryGetRootFieldBySpan(roots, key, out var owner, out _) && !name.SequenceEqual(owner.Name))
            throw ResponseKeyConflict(key, owner.Name);
    }

    internal static InvalidOperationException ResponseKeyConflict(ReadOnlySpan<char> key, string owner)
        => new($"Response key '{key}' already belongs to '{owner}'.");

    private static FieldDefinition ProcessComplexFieldSegments(Dictionary<string, FieldDefinition> fieldDefinitions, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, ref SpanPathBuilder pathBuilder, OperationType operationType)
    {
        fieldPath = Helpers.ParseFieldTypeFromPath(fieldPath, fieldType, out var parsedFieldType);

        FieldDefinition? parentField = null;
        FieldDefinition? result = null;

        while (fieldPath.Length > 0)
        {
            ExtractNextSegment(fieldPath, out var segment, out var remaining);

            if (!segment.Name.IsWhiteSpace())
            {
                if (parentField is null && segment.HasAlias)
                    EnsureAliasIsFree(fieldDefinitions, segment.Name, segment.Alias, operationType);

                // A mutation executes once per distinct root response key. Keep that same key
                // in descendant paths so a captured builder can find the correct ancestor.
                var useAlias = parentField is null && segment.HasAlias &&
                    UseAliasAsRootKey(fieldDefinitions, operationType, segment.Name, segment.Alias);
                pathBuilder.Append(useAlias ? segment.Alias : segment.Name);
                var typeToUse = !segment.ParsedType.IsEmpty ? segment.ParsedType : parsedFieldType;

                if (parentField == null)
                {
                    // Root level
                    result = ProcessFieldSegment(fieldDefinitions, segment, arguments, typeToUse, pathBuilder.AsSpan(), metadata);
                }
                else
                {
                    // Nested level. parentField is an ancestor of whatever this segment (or a
                    // later one) mutates — only the last fragment ever carries arguments, but
                    // every field visited on the way there must lose its memoized fingerprint.
                    if (arguments is { Count: > 0 })
                    {
                        parentField.ClearMergeMemo();
                    }
                    var children = parentField._children ??= new FieldChildren();
                    result = ProcessFieldSegment(children, segment, arguments, typeToUse, pathBuilder.AsSpan(), metadata);
                }

                parentField = result;
            }

            fieldPath = remaining;
        }

        return result!;
    }

    private static FieldDefinition ProcessComplexFieldSegments(FieldDefinition rootParent, ReadOnlySpan<char> fieldPath, ReadOnlySpan<char> fieldType, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, ref SpanPathBuilder pathBuilder)
    {
        fieldPath = Helpers.ParseFieldTypeFromPath(fieldPath, fieldType, out var parsedFieldType);

        var currentParent = rootParent;
        FieldDefinition? result = null;

        while (fieldPath.Length > 0)
        {
            ExtractNextSegment(fieldPath, out var segment, out var remaining);

            if (!segment.Name.IsWhiteSpace())
            {
                pathBuilder.Append(segment.Name);
                var typeToUse = !segment.ParsedType.IsEmpty ? segment.ParsedType : parsedFieldType;
                // currentParent is an ancestor of whatever this segment (or a later one) mutates —
                // see the root-Dict variant above for the full invalidation rationale.
                if (arguments is { Count: > 0 })
                {
                    currentParent.ClearMergeMemo();
                }
                var children = currentParent._children ??= new FieldChildren();
                result = ProcessFieldSegment(children, segment, arguments, typeToUse, pathBuilder.AsSpan(), metadata);
                currentParent = result;
            }

            fieldPath = remaining;
        }

        return result!;
    }

    /// <summary>
    /// Processes a field segment for complex field creation — root-Dict variant.
    /// </summary>
    private static FieldDefinition ProcessFieldSegment(Dictionary<string, FieldDefinition> currentFields, SpanSegment segment, IDictionary<string, object?>? arguments, ReadOnlySpan<char> parsedFieldType, ReadOnlySpan<char> rootKey, Dictionary<string, object?>? metadata)
    {
        if (!TryGetRootFieldBySpan(currentFields, rootKey, out var field, out var segmentKey))
        {
            return CreateNewField(currentFields, segmentKey, segment, arguments, parsedFieldType, rootKey, metadata);
        }

        return UpdateExistingField(currentFields, segment, field, arguments, parsedFieldType, segmentKey);
    }

    /// <summary>
    /// Processes a field segment for complex field creation — FieldChildren variant.
    /// </summary>
    private static FieldDefinition ProcessFieldSegment(FieldChildren children, SpanSegment segment, IDictionary<string, object?>? arguments, ReadOnlySpan<char> parsedFieldType, ReadOnlySpan<char> fullPath, Dictionary<string, object?>? metadata)
    {
        var field = FindExistingSegmentChild(children, segment);
        if (field is null)
        {
            return CreateNewField(children, segment, arguments, parsedFieldType, fullPath, metadata);
        }

        return UpdateExistingField(children, segment, field, arguments, parsedFieldType);
    }

    /// <summary>
    /// Finds a child matching <paramref name="segment"/>. For the LAST fragment of a complex path,
    /// identity is (Name, alias) — not Name alone — because two children may legitimately share a
    /// Name while differing by alias (distinct response keys), e.g. adding <c>"aliasA:id"</c> then
    /// <c>"aliasB:id"</c> under the same parent must produce two siblings, not collapse the second
    /// into the first. Intermediate (non-last) segments route purely by Name, exactly like dotted
    /// paths: a path addresses an intermediate node structurally by name, and an alias set on it
    /// (e.g. <c>"alias:profile.displayName:name"</c>) is rendering metadata, not routing identity —
    /// a LATER reference to the same node via its bare name (e.g. <c>"profile.userEmail:email"</c>)
    /// must still resolve to that one node, never fork a duplicate.
    /// </summary>
    private static FieldDefinition? FindExistingSegmentChild(FieldChildren children, SpanSegment segment)
    {
        return segment.IsLastFragment
            ? FindChildForSelection(children, segment.Name, segment.Alias)
            : children.Find(segment.Name);
    }

    /// <summary>
    /// Finds the child a selection of <paramref name="name"/> with an optional
    /// <paramref name="alias"/> (empty when none) merges into.
    /// </summary>
    internal static FieldDefinition? FindChildForSelection(FieldChildren children, ReadOnlySpan<char> name, ReadOnlySpan<char> alias)
    {
        var candidate = children.Find(name);
        if (candidate is null) return null;
        if (AliasMatches(alias, candidate)) return candidate;

        foreach (var f in children.AsSpan())
        {
            if (f.Name.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase) && AliasMatches(alias, f))
                return f;
        }
        return null;
    }

    // An existing child with NO alias yet always matches — it hasn't picked a response-key identity
    // yet, so the incoming selection either confirms the unaliased identity or adopts its alias onto
    // it. Once a child HAS an alias, only the same alias matches: a same-named selection carrying a
    // DIFFERENT (or absent) alias is a distinct sibling.
    private static bool AliasMatches(ReadOnlySpan<char> alias, FieldDefinition field)
        => field._alias is null || alias.Equals(field._alias.AsSpan(), StringComparison.Ordinal);

    /// <summary>
    /// Creates a new field for complex field processing — root-Dict variant. <paramref name="segmentKey"/>
    /// is the already-materialized dictionary key for the root (computed once by the
    /// caller's failed probe via <see cref="TryGetRootFieldBySpan"/>), reused here for the insert
    /// instead of calling <see cref="ReadOnlySpan{T}.ToString"/> a second time.
    /// </summary>
    private static FieldDefinition CreateNewField(Dictionary<string, FieldDefinition> currentFields, string segmentKey, SpanSegment segment, IDictionary<string, object?>? arguments, ReadOnlySpan<char> parsedFieldType, ReadOnlySpan<char> fullPath, Dictionary<string, object?>? metadata)
    {
        var (fieldArgs, fieldMetadata) = ResolveSegmentArgsAndMetadata(segment, arguments, metadata);
        var fieldType = ResolveSegmentFieldType(segment, parsedFieldType);
        var field = Helpers.CreateFieldDefinition(segment.Name, fieldType, segment.Alias, fieldArgs, fullPath, fieldMetadata);
        currentFields[segmentKey] = field;
        return field;
    }

    /// <summary>
    /// Creates a new field for complex field processing — FieldChildren variant.
    /// </summary>
    private static FieldDefinition CreateNewField(FieldChildren children, SpanSegment segment, IDictionary<string, object?>? arguments, ReadOnlySpan<char> parsedFieldType, ReadOnlySpan<char> fullPath, Dictionary<string, object?>? metadata)
    {
        var (fieldArgs, fieldMetadata) = ResolveSegmentArgsAndMetadata(segment, arguments, metadata);
        var fieldType = ResolveSegmentFieldType(segment, parsedFieldType);
        var field = Helpers.CreateFieldDefinition(segment.Name, fieldType, segment.Alias, fieldArgs, fullPath, fieldMetadata);
        children.Append(field);
        return field;
    }

    private static (IDictionary<string, object?>? args, Dictionary<string, object?>? meta) ResolveSegmentArgsAndMetadata(SpanSegment segment, IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata)
        => segment.IsLastFragment ? (arguments, metadata) : (null, null);

    private static ReadOnlySpan<char> ResolveSegmentFieldType(SpanSegment segment, ReadOnlySpan<char> parsedFieldType)
    {
        if (segment.IsLastFragment) return segment.HasParsedType ? segment.ParsedType : parsedFieldType;
        return segment.HasParsedType && segment.ParsedType.SequenceEqual(Constants.ArrayTypeMarkerSpan)
            ? Constants.ArrayTypeMarkerSpan
            : Constants.ObjectFieldTypeSpan;
    }

    /// <summary>
    /// Updates an existing field during complex field processing — root-Dict variant.
    /// </summary>
    private static FieldDefinition UpdateExistingField(Dictionary<string, FieldDefinition> currentFields, SpanSegment segment, FieldDefinition field, IDictionary<string, object?>? arguments, ReadOnlySpan<char> parsedFieldType, string fieldKey)
    {
        if (!ApplyIntermediateUpdates(segment, field)) return field;

        if (arguments?.Count > 0)
        {
            field = currentFields[fieldKey] = field.MergeFieldArguments(arguments);
        }
        ApplyParsedFieldType(field, parsedFieldType);
        return field;
    }

    private static FieldDefinition UpdateExistingField(FieldChildren children, SpanSegment segment, FieldDefinition field, IDictionary<string, object?>? arguments, ReadOnlySpan<char> parsedFieldType)
    {
        if (!ApplyIntermediateUpdates(segment, field)) return field;

        if (arguments?.Count > 0)
        {
            var mergedField = field.MergeFieldArguments(arguments);
            // Replace by REFERENCE: field was matched by (Name, alias) in FindExistingSegmentChild,
            // and a name-keyed Set could instead overwrite a different same-named/different-alias sibling.
            children.ReplaceReference(field, mergedField);
            field = mergedField;
        }
        ApplyParsedFieldType(field, parsedFieldType);
        return field;
    }

    // Mutates intermediate-segment metadata (alias, object-promotion). Returns true when the
    // segment is the last fragment and the caller should continue with last-fragment updates.
    private static bool ApplyIntermediateUpdates(SpanSegment segment, FieldDefinition field)
    {
        // segment.HasAlias <=> !Alias.IsEmpty by SpanSegment's invariant.
        if (segment.HasAlias && field._alias is null)
        {
            field._alias = segment.Alias.ToString();
        }
        if (!segment.IsLastFragment && field.ShouldConvertToObjectType())
        {
            field._type = Constants.ObjectFieldType;
        }
        return segment.IsLastFragment;
    }

    private static void ApplyParsedFieldType(FieldDefinition field, ReadOnlySpan<char> parsedFieldType)
    {
        if (!parsedFieldType.Equals(Constants.DefaultFieldTypeSpan, StringComparison.OrdinalIgnoreCase)
            && !field._type.AsSpan().Equals(parsedFieldType, StringComparison.OrdinalIgnoreCase))
        {
            field._type = parsedFieldType.ToString();
        }
    }

    /// <summary>
    /// Creates or merges a field definition into the target collection — root-Dict variant.
    /// </summary>
    internal static FieldDefinition CreateOrMergeField(Dictionary<string, FieldDefinition> fields, FieldDefinition fieldDefinition, string? responseKey = null)
    {
        // Name and path fallbacks would collapse distinct aliases of the same mutation.
        var existingField = responseKey is null
            ? Helpers.FindExistingField(fields, fieldDefinition)
            : fields.GetValueOrDefault(responseKey);
        if (existingField != null)
        {
            var mergedField = existingField.MergeFieldArguments(fieldDefinition._arguments);
            fields[responseKey ?? existingField.Name] = mergedField;
            return mergedField;
        }

        var newField = CloneFieldDefinitionForMerge(fieldDefinition);
        fields[responseKey ?? fieldDefinition.Name] = newField;
        return newField;
    }

    /// <summary>
    /// Creates or merges a field definition into the target collection — FieldChildren variant.
    /// </summary>
    internal static FieldDefinition CreateOrMergeField(FieldChildren children, FieldDefinition fieldDefinition)
    {
        var existingField = Helpers.FindExistingField(children, fieldDefinition);
        if (existingField != null)
        {
            var mergedField = existingField.MergeFieldArguments(fieldDefinition._arguments);
            // Replace by REFERENCE, not by name: existingField was matched by (Name, alias) above,
            // and a name-keyed replace could instead overwrite a different same-named sibling that
            // carries a different alias (see FieldChildren.ReplaceReference).
            children.ReplaceReference(existingField, mergedField);
            return mergedField;
        }

        var newField = CloneFieldDefinitionForMerge(fieldDefinition);
        children.Append(newField);
        return newField;
    }

    private static FieldDefinition CloneFieldDefinitionForMerge(FieldDefinition fieldDefinition)
    {
        return Helpers.CreateFieldDefinition(
            fieldDefinition.Name,
            fieldDefinition._type.AsSpan(),
            fieldDefinition._alias,
            fieldDefinition._arguments,
            fieldDefinition.Path,
            fieldDefinition._metadata);
    }

    private static void ExtractDottedSegment(ReadOnlySpan<char> fieldPath, int pathStart, out SpanSegment segment, out int nextStart)
    {
        var dotIndex = fieldPath.Slice(pathStart).IndexOf('.');
        var isLastSegment = dotIndex == -1;
        var segmentEnd = isLastSegment ? fieldPath.Length : pathStart + dotIndex;
        var segmentSpan = fieldPath.Slice(pathStart, segmentEnd - pathStart);
        nextStart = isLastSegment ? fieldPath.Length : segmentEnd + 1;
        
        segment = new SpanSegment(segmentSpan, ReadOnlySpan<char>.Empty, isLastSegment, ReadOnlySpan<char>.Empty);
    }

    private static void ExtractDottedSegmentWithPath(ReadOnlySpan<char> fieldPath, out SpanSegment segment, out ReadOnlySpan<char> remainingPath)
    {
        var dotIndex = fieldPath.IndexOf('.');
        var isLastSegment = dotIndex == -1;
        var segmentSpan = isLastSegment ? fieldPath : fieldPath[..dotIndex];
        remainingPath = isLastSegment ? ReadOnlySpan<char>.Empty : fieldPath[(dotIndex + 1)..];
        
        segment = new SpanSegment(segmentSpan, ReadOnlySpan<char>.Empty, isLastSegment, ReadOnlySpan<char>.Empty);
    }

    internal static void ExtractNextSegment(ReadOnlySpan<char> fieldPath, out SpanSegment segment, out ReadOnlySpan<char> remaining)
    {
        var nextDot = fieldPath.IndexOf('.');
        var isLastFragment = nextDot == -1;
        var currentPart = isLastFragment ? fieldPath : fieldPath[..nextDot];
        var trimmedPart = currentPart.Trim();

        // Parse and remove type information from the segment
        var cleanedPath = Helpers.ParseFieldTypeFromPath(trimmedPart, Constants.DefaultFieldType, out var parsedType);

        // Parse field name and alias from cleanedPath: only exactly 2 non-empty trimmed
        // colon-separated parts mean alias:name. Span-based equivalent of
        // Split(':', TrimEntries | RemoveEmptyEntries) without the string/array allocations.
        ParseAliasAndName(cleanedPath, out var name, out var alias, out var malformed);

        // Only include parsed type if it's not the default
        var typeToInclude = parsedType.SequenceEqual(Constants.DefaultFieldTypeSpan) ? ReadOnlySpan<char>.Empty : parsedType;

        // Reject a colon that produced an empty alias/name part (e.g. "a : b" → ": b", or
        // "alias:"): folding the stray colon back into the field name emits invalid GraphQL such
        // as a field literally named ": b". Throw a clear error instead.
        if (malformed)
        {
            throw MalformedComplexSegment(trimmedPart);
        }

        segment = new SpanSegment(name, alias, isLastFragment, typeToInclude);
        remaining = isLastFragment ? ReadOnlySpan<char>.Empty : fieldPath[(nextDot + 1)..];
    }

    private static ArgumentException MalformedComplexSegment(ReadOnlySpan<char> segment)
        => new($"Malformed field segment '{segment.ToString()}'. Use 'alias:name' (no spaces around ':') and put any type before a single space, e.g. 'Type alias:name'.");

    /// <summary>
    /// Splits <paramref name="cleanedPath"/> on ':' into trimmed non-empty parts. Exactly two
    /// parts mean <c>alias:name</c>; a colon-free segment is the name with no alias. A colon that
    /// yields an empty alias or name part (e.g. <c>": name"</c> or <c>"alias:"</c>) sets
    /// <paramref name="malformed"/> so the caller can reject it rather than folding the stray
    /// colon back into a field name and emitting invalid GraphQL. Three or more parts still fall
    /// back to treating the whole segment as the name (unchanged from prior behavior).
    /// </summary>
    private static void ParseAliasAndName(ReadOnlySpan<char> cleanedPath, out ReadOnlySpan<char> name, out ReadOnlySpan<char> alias, out bool malformed)
    {
        malformed = false;

        if (cleanedPath.IndexOf(':') < 0)
        {
            name = cleanedPath.Trim();
            alias = ReadOnlySpan<char>.Empty;
            return;
        }

        ReadOnlySpan<char> first = default, second = default;
        var partCount = 0;
        var emptyPartSeen = false;
        var rest = cleanedPath;
        while (true)
        {
            var colonIndex = rest.IndexOf(':');
            var part = (colonIndex < 0 ? rest : rest[..colonIndex]).Trim();
            if (part.IsEmpty)
            {
                emptyPartSeen = true;
            }
            else
            {
                if (partCount == 0) first = part;
                else if (partCount == 1) second = part;
                partCount++;
                if (partCount > 2) break;
            }
            if (colonIndex < 0) break;
            rest = rest[(colonIndex + 1)..];
        }

        if (partCount == 2)
        {
            alias = first;
            name = second;
            return;
        }

        // A colon that produced an empty alias/name part (e.g. ": name") is malformed: surface it
        // instead of folding the stray colon back into the name. Other shapes (three or more
        // parts) keep the historical whole-segment-as-name fallback.
        name = cleanedPath.Trim();
        alias = ReadOnlySpan<char>.Empty;
        malformed = emptyPartSeen && partCount < 2;
    }
}
