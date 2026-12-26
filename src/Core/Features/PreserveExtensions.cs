using System.Runtime.CompilerServices;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using NGql.Core.Extensions;

namespace NGql.Core.Features;

/// <summary>
/// Extension methods for preserving specific QueryBuilder fields based on specified paths.
/// </summary>
internal static class PreserveExtensions
{
    /// <summary>
    /// Preserves only the fields that match or are descendants of the specified paths.
    /// </summary>
    /// <param name="query">The query builder to preserve fields from.</param>
    /// <param name="fieldPaths">The field paths to preserve.</param>
    /// <returns>A new QueryBuilder instance with only the preserved fields.</returns>
    public static QueryBuilder Preserve(this QueryBuilder query, params string[]? fieldPaths)
    {
        if (fieldPaths == null || fieldPaths.Length == 0)
            return query;

        var newQuery = QueryBuilder.CreateDefaultBuilder(query.Definition.Name);
        newQuery.Definition.OperationType = query.Definition.OperationType;
        if (query.Definition._fields?.Comparer is QueryKeyComparer comparer)
            newQuery.Definition._fields = new(comparer);
        
        // Copy merging strategy and metadata
        newQuery.Definition.MergingStrategy = query.Definition.MergingStrategy;
        if (query.Definition._metadata != null)
        {
            foreach (var metadata in query.Definition.Metadata)
            {
                newQuery.Definition.MetadataInternal[metadata.Key] = metadata.Value;
            }
        }

        foreach (var targetPath in fieldPaths)
        {
            ExtractMatchingFields(query.Definition, newQuery.Definition.FieldsInternal, targetPath.AsSpan());
        }

        // Mutation roots execute serially in source order, regardless of the order of requested paths.
        if (newQuery.Definition.OperationType == OperationType.Mutation && newQuery.Definition.FieldsInternal.Count > 1)
        {
            var selected = newQuery.Definition.FieldsInternal;
            var ordered = new Dictionary<string, FieldDefinition>(selected.Count, selected.Comparer);
            foreach (var key in query.Definition.FieldsInternal.Keys)
            {
                if (selected.TryGetValue(key, out var field)) ordered.Add(key, field);
            }
            newQuery.Definition._fields = ordered;
        }

        // Carry over the named-fragment definitions the preserved tree still references —
        // spreads without their definitions render as broken GraphQL the server rejects.
        CopyReferencedNamedFragments(query.Definition, newQuery.Definition);

        // Extract variables from all preserved fields
        ExtractVariables(newQuery.Definition, newQuery.Definition.VariableSink, query.Definition.ActiveVariables);

        return newQuery;
    }

    /// <summary>
    /// Copies into <paramref name="targetDefinition"/> every named-fragment definition that the
    /// preserved field tree references via spreads, following spreads transitively through the
    /// copied fragments themselves. Unreferenced definitions are skipped — GraphQL rejects
    /// operations with unused fragments. Undeclared spread names are left alone (NGql is
    /// schemaless; they render verbatim and the server reports them).
    /// </summary>
    private static void CopyReferencedNamedFragments(QueryDefinition sourceDefinition, QueryDefinition targetDefinition)
    {
        var declared = sourceDefinition._namedFragments;
        if (declared is not { Count: > 0 } || targetDefinition._fields is not { Count: > 0 }) return;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        foreach (var field in targetDefinition._fields.Values)
        {
            CollectSpreadNames(field, seen, pending);
        }

        while (pending.Count > 0)
        {
            var name = pending.Pop();
            if (!declared.TryGetValue(name, out var fragment)) continue;

            var clone = fragment.DeepClone();
            targetDefinition._namedFragments ??= new Dictionary<string, NamedFragmentDefinition>(StringComparer.Ordinal);
            targetDefinition._namedFragments[name] = clone;

            CollectFragmentBodySpreadNames(clone._fields, clone._fragments, clone._spreadFragments, seen, pending);
        }
    }

    private static void CollectSpreadNames(FieldDefinition field, HashSet<string> seen, Stack<string> pending)
        => CollectFragmentBodySpreadNames(field._children, field._fragments, field._spreadFragments, seen, pending);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3267:Loops should be simplified using the \"Where\" LINQ method",
        Justification = "HashSet.Add is the filter AND the side effect — a Where(seen.Add) would hide the mutation; plain loops also avoid enumerator allocations on the preserve path.")]
    private static void CollectFragmentBodySpreadNames(
        FieldChildren? fields,
        Dictionary<string, InlineFragmentDefinition>? fragments,
        List<string>? spreads,
        HashSet<string> seen,
        Stack<string> pending)
    {
        if (spreads is { Count: > 0 })
        {
            foreach (var name in spreads)
            {
                if (seen.Add(name)) pending.Push(name);
            }
        }

        if (fragments is { Count: > 0 })
        {
            foreach (var fragment in fragments.Values)
            {
                CollectFragmentBodySpreadNames(fragment._fields, fragment._fragments, fragment._spreadFragments, seen, pending);
            }
        }

        if (fields is { Count: > 0 })
        {
            foreach (var child in fields.AsSpan())
            {
                CollectSpreadNames(child, seen, pending);
            }
        }
    }

    private static void ExtractMatchingFields(QueryDefinition source,
        Dictionary<string, FieldDefinition> targetFields, ReadOnlySpan<char> path)
    {
        var isLeafPath = SplitFirstSegment(path, out var currentSegment, out var remainingPath);

        FieldDefinition? fieldDef;
        string fieldKey;
        if (source.OperationType == OperationType.Mutation)
        {
            fieldDef = QueryMap.FindMutationRoot(source.FieldsInternal, currentSegment);
            if (fieldDef is null) return;
            fieldKey = fieldDef._effectiveName;
        }
        else
        {
            var match = FindFieldByNameOrAlias(source.FieldsInternal, currentSegment);
            if (!match.HasValue) return;
            (fieldKey, fieldDef) = match.Value;
        }

        if (isLeafPath)
        {
            // Deep-clone the preserved subtree: storing the source reference would alias the
            // two builders, letting later mutations of either leak into the other (the
            // role-based filtering scenario hands the preserved query out while the source
            // keeps evolving).
            targetFields[fieldKey] = fieldDef.DeepClone();
            return;
        }

        if (fieldDef._children is null) return;

        var existing = GetOrAddTargetChild(targetFields, fieldKey, fieldDef);
        ExtractMatchingFields(fieldDef._children, existing._children!, remainingPath);
    }

    private static void ExtractMatchingFields(FieldChildren sourceFields, FieldChildren targetFields, ReadOnlySpan<char> path)
    {
        var isLeafPath = SplitFirstSegment(path, out var currentSegment, out var remainingPath);

        var field = FindChildByNameOrAlias(sourceFields, currentSegment);
        if (field is null) return;

        // A name-only update would overwrite another alias of the same underlying field.
        var existing = Helpers.FindByOrdinalNameAndAlias(targetFields, field.Name, field._alias);
        if (isLeafPath)
        {
            var clone = field.DeepClone();
            if (existing is null) targetFields.Append(clone);
            else targetFields.ReplaceReference(existing, clone);
            return;
        }

        if (field._children is null) return;
        if (existing is null)
        {
            existing = CloneFieldWithoutChildren(field);
            targetFields.Append(existing);
        }
        existing._children ??= new FieldChildren();
        ExtractMatchingFields(field._children, existing._children, remainingPath);
    }

    private static bool SplitFirstSegment(ReadOnlySpan<char> path, out ReadOnlySpan<char> current, out ReadOnlySpan<char> remaining)
    {
        var dot = path.IndexOf('.');
        if (dot < 0)
        {
            current = path;
            remaining = ReadOnlySpan<char>.Empty;
            return true;
        }
        current = path[..dot];
        remaining = path[(dot + 1)..];
        return false;
    }

    private static FieldDefinition? FindChildByNameOrAlias(FieldChildren children, ReadOnlySpan<char> segment)
    {
#if NET9_0_OR_GREATER
        // Wide selections already have a name index. Only trust a hit whose current
        // response key is the name itself. .NET 8 would allocate a string to probe it.
        if (children.Find(segment) is { _alias: null } plain && segment.SequenceEqual(plain.Name)) return plain;
#endif
        // A later response key may match exactly, even after a case-insensitive hit.
        FieldDefinition? byResponseKey = null;
        FieldDefinition? byName = null;
        foreach (var field in children.AsSpan())
        {
            var key = field._effectiveName.AsSpan();
            if (segment.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                if (segment.SequenceEqual(key)) return field;
                byResponseKey ??= field;
            }
            else if (field._alias is not null && byName is null && segment.Equals(field.Name.AsSpan(), StringComparison.OrdinalIgnoreCase))
                byName = field;
        }
        return byResponseKey ?? byName;
    }

    private static FieldDefinition GetOrAddTargetChild(Dictionary<string, FieldDefinition> target, string fieldKey, FieldDefinition source)
    {
        if (!target.TryGetValue(fieldKey, out var existing))
        {
            existing = CloneFieldWithoutChildren(source);
            target[fieldKey] = existing;
        }
        existing._children ??= new FieldChildren();
        return existing;
    }

    /// <summary>
    /// Creates a shallow clone of a field without its children, preserving arguments, metadata,
    /// and directives.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static FieldDefinition CloneFieldWithoutChildren(FieldDefinition source)
    {
        // FieldDefinition._type is always set by every constructor; the null-coalesce was
        // a defensive guard for the rare `with { Type = null }` path and never fires here.
        // Arguments are copied, not referenced — intermediate path nodes must be isolated
        // from the source the same way leaf subtrees are (Where on a preserved intermediate
        // would otherwise mutate the source's argument dictionary).
        var cloned = new FieldDefinition(
            source.Name,
            source._type!,
            source.Alias,
            source._arguments is null ? null : new SortedDictionary<string, object?>(source._arguments, StringComparer.OrdinalIgnoreCase))
        {
            Path = source.Path
        };

        cloned.IsNeverMerge = source.IsNeverMerge;

        if (source._metadata != null)
        {
            foreach (var meta in source._metadata)
            {
                cloned.Metadata[meta.Key] = meta.Value;
            }
        }

        // An intermediate node on a preserved path (e.g. "user" when preserving "user.id") can
        // itself carry a conditional include/skip directive that gates the whole subtree beneath
        // it — dropping it here would silently make the preserved projection unconditional where
        // the source was conditional. FieldDirective is an immutable record, so sharing the list
        // entries is safe; only the LIST needs to be a fresh instance so mutating the clone's
        // directives can never reach back into the source.
        cloned._directives = source._directives is { Count: > 0 }
            ? new List<FieldDirective>(source._directives)
            : null;

        return cloned;
    }

    // All call sites pre-check the fields collection for null (NavigatePath, PreserveAtPath,
    // QueryDefinitionExtensions.NavigatePath); the parameter could safely be tightened but
    // is kept nullable to preserve the existing internal API signature.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static KeyValuePair<string, FieldDefinition>? FindFieldByNameOrAlias(IReadOnlyDictionary<string, FieldDefinition>? fields, ReadOnlySpan<char> nameOrAlias)
    {
        // PreserveAtPath uses the returned key to construct a path for Build(). A child
        // name alone cannot distinguish two aliases of the same underlying field.
        if (fields is FieldChildren children)
        {
            var child = FindChildByNameOrAlias(children, nameOrAlias);
            return child is null ? null : new KeyValuePair<string, FieldDefinition>(child._effectiveName, child);
        }

        KeyValuePair<string, FieldDefinition>? fallback = null;
        KeyValuePair<string, FieldDefinition>? response = null;
        foreach (var kvp in fields!)
        {
            var field = kvp.Value;
            if (nameOrAlias.SequenceEqual(field._effectiveName)) return kvp;
            if (response is null && nameOrAlias.Equals(field._effectiveName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                response = kvp;

            // A dictionary key can be an aliased root's original name. A later root
            // with that response key wins over the backwards-compatible name lookup.
            if (fallback is null && (nameOrAlias.Equals(kvp.Key.AsSpan(), StringComparison.OrdinalIgnoreCase)
                || (field._alias is not null && nameOrAlias.Equals(field.Name.AsSpan(), StringComparison.OrdinalIgnoreCase))))
                fallback = kvp;
        }

        return response ?? fallback;
    }

    // Named fragments are stored separately from their spreads. Visit each definition once,
    // even when it is spread in several places or the spreads form a cycle.
    internal static void ExtractVariables(QueryDefinition definition, SortedSet<Variable> variables,
        OperationVariables? declarations = null)
    {
        foreach (var field in definition.FieldsInternal.Values)
        {
            ExtractVariablesFromField(field, variables, declarations);
        }

        if (definition._namedFragments is null) return;
        foreach (var fragment in definition._namedFragments.Values)
        {
            ExtractSelectionVariables(fragment._fields, fragment._fragments, variables, declarations);
        }
    }

    private static void ExtractVariablesFromField(FieldDefinition field, SortedSet<Variable> variables,
        OperationVariables? declarations)
    {
        if (field._arguments?.Count > 0)
        {
            Helpers.ExtractVariablesFromValue(field._arguments, variables);
        }
        ExtractDirectiveVariables(field._directives, variables, declarations);
        ExtractSelectionVariables(field._children, field._fragments, variables, declarations);
    }

    private static void ExtractSelectionVariables(FieldChildren? fields,
        Dictionary<string, InlineFragmentDefinition>? fragments, SortedSet<Variable> variables,
        OperationVariables? declarations)
    {
        if (fields is not null)
        {
            foreach (var field in fields.AsSpan())
            {
                ExtractVariablesFromField(field, variables, declarations);
            }
        }

        if (fragments is null) return;
        foreach (var fragment in fragments.Values)
        {
            ExtractDirectiveVariables(fragment._directives, variables, declarations);
            ExtractSelectionVariables(fragment._fields, fragment._fragments, variables, declarations);
        }
    }

    private static void ExtractDirectiveVariables(List<FieldDirective>? directives, SortedSet<Variable> variables,
        OperationVariables? declarations)
    {
        if (directives is null) return;
        foreach (var directive in directives)
        {
            if (directive.IsUntypedCondition && directive.Arguments?["if"] is Variable condition)
            {
                if (variables is OperationVariables.LiveReferences live) live.AddCondition(condition.Name);
                else if (variables is OperationVariables target)
                    target.Promote(ResolveCondition(condition, declarations));
                continue;
            }
            Helpers.ExtractVariablesFromValue(directive.Arguments, variables);
        }
    }

    // The string overload stores Boolean! as a placeholder. Preserve the type declared by
    // the source operation even when the selection containing the typed use is omitted.
    private static Variable ResolveCondition(Variable condition, OperationVariables? declarations)
    {
        if (declarations is null) return condition;
        foreach (var variable in declarations)
        {
            if (variable.Name == condition.Name) return variable;
        }
        return condition;
    }
}
