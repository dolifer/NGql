using NGql.Core.Abstractions;
using NGql.Core.Builders;
using NGql.Core.Exceptions;
using NGql.Core.Extensions;

namespace NGql.Core.Features;

/// <summary>
/// Handles merging of query definitions using different strategies
/// </summary>
internal static class QueryMerger
{
    /// <summary>
    /// Merges an incoming query definition into the target query definition, updating all related state.
    /// </summary>
    public static void MergeQuery(
        QueryDefinition targetDefinition,
        QueryMap queryMap,
        QueryBuilder? queryBuilder,
        in QueryDefinition incomingQuery)
    {
        // Validate all response keys before importing even the first variable, fragment or root.
        if (targetDefinition._fields is { Count: > 0 } roots && incomingQuery._fields is { } incoming &&
            GetEffectiveMergingStrategy(targetDefinition.MergingStrategy, incomingQuery.MergingStrategy) == MergingStrategy.MergeByDefault)
        {
            foreach (var field in incoming.Values)
            {
                if (targetDefinition.OperationType == OperationType.Mutation || field._alias is not null)
                    FieldFactory.EnsureAliasIsFree(roots, field.Name, field._effectiveName, targetDefinition.OperationType);
            }
        }

        // Named fragments are operation-scoped, not field-scoped: merge them even when the incoming
        // query declares nothing but fragments (an unusual but valid shape — the renderer emits
        // declared-but-unused fragment definitions).
        // Re-checking variable use walks the whole operation, so only ask for it when this merge can
        // overwrite an argument or a conditional directive.
        if (targetDefinition._variables is { } variables && CanOverwrite(targetDefinition, incomingQuery))
            variables.MarkReplaced();
        MergeNamedFragments(targetDefinition, incomingQuery);
        MergeVariables(targetDefinition, incomingQuery);

        if (incomingQuery._fields == null || incomingQuery._fields.Count == 0) return;

        var beforeCount = targetDefinition.FieldsInternal.Count;
        ApplyFieldMerge(targetDefinition, incomingQuery, targetDefinition.MergingStrategy, queryMap);

        if (targetDefinition.FieldsInternal.Count != beforeCount)
        {
            queryMap.UpdateRootMapping(targetDefinition);
        }
    }

    // A default merge overwrites same-named fields. Field-path merging requires equal arguments
    // first, but merges fragment bodies without that check.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3267:Loops should be simplified using LINQ",
        Justification = "Runs on every Include; LINQ would allocate an enumerator and a delegate.")]
    private static bool CanOverwrite(QueryDefinition target, QueryDefinition incoming)
    {
        if (GetEffectiveMergingStrategy(target.MergingStrategy, incoming.MergingStrategy) == MergingStrategy.MergeByDefault ||
            incoming._namedFragments is { Count: > 0 })
            return true;

        if (incoming._fields is null) return false;
        foreach (var field in incoming._fields.Values)
        {
            if (HasInlineFragments(field)) return true;
        }
        return false;
    }

    private static bool HasInlineFragments(FieldDefinition field)
    {
        if (field._fragments is { Count: > 0 }) return true;
        if (field._children is null) return false;
        foreach (var child in field._children.AsSpan())
        {
            if (HasInlineFragments(child)) return true;
        }
        return false;
    }

    /// <summary>
    /// Merges every named fragment the incoming query declares into <paramref name="targetDefinition"/>
    /// using the target's <see cref="QueryDefinition.GetOrAddNamedFragment"/> collision semantics:
    /// same name + same <c>onType</c> reuses the existing fragment (and merges its body); same name +
    /// a DIFFERENT <c>onType</c> throws <see cref="InvalidOperationException"/>. Each fragment's body
    /// (fields, nested inline fragments, and spreads) is deep-cloned before entering the target so the
    /// merged operation never aliases the source's fragment definitions.
    /// </summary>
    private static void MergeNamedFragments(QueryDefinition targetDefinition, in QueryDefinition incomingQuery)
    {
        var incomingFragments = incomingQuery._namedFragments;
        if (incomingFragments is not { Count: > 0 }) return;

        foreach (var incoming in incomingFragments.Values)
        {
            // Throws InvalidOperationException on a name collision with a conflicting onType —
            // reuses the existing declaration semantics rather than inventing new merge rules.
            var target = targetDefinition.GetOrAddNamedFragment(incoming.Name, incoming.OnType);
            MergeNamedFragmentBody(target, incoming);
        }
    }

    private static void MergeNamedFragmentBody(NamedFragmentDefinition target, NamedFragmentDefinition incoming)
    {
        if (incoming._fields is { Count: > 0 })
        {
            var targetFields = target.GetOrCreateFieldsStore();
            foreach (var child in incoming._fields.AsSpan())
            {
                FieldBuilder.Include(targetFields, child);
            }
        }

        FieldDefinitionExtensions.MergeInlineFragmentsInto(ref target._fragments, incoming._fragments);
        FieldDefinitionExtensions.MergeSpreadNamesInto(ref target._spreadFragments, incoming._spreadFragments);
    }

    private static void MergeVariables(QueryDefinition targetDefinition, in QueryDefinition incomingQuery)
    {
        var incomingVars = incomingQuery.ActiveVariables;
        if (incomingVars is null || incomingVars.Count == 0) return;

        targetDefinition.VariableSink.MergeFrom(incomingVars);
    }

    /// <summary>
    /// Mutates <paramref name="targetDefinition"/>'s root fields in place by applying every field
    /// from the incoming query according to the resolved merging strategy. Avoids the O(N)
    /// copy-out / copy-back of the existing approach so a chain of <c>Include()</c>s is O(K) per
    /// call instead of O(N+K).
    /// </summary>
    private static void ApplyFieldMerge(
        QueryDefinition targetDefinition,
        QueryDefinition incomingQuery,
        MergingStrategy rootStrategy,
        QueryMap queryMap)
    {
        var fields = targetDefinition.FieldsInternal;
        var strategy = GetEffectiveMergingStrategy(rootStrategy, incomingQuery.MergingStrategy);
        var queryName = incomingQuery.Name;
        // Preserve sibling aliases selected together in one query. Independent queries may
        // still merge compatible fields by path, even when their root aliases differ.
        Dictionary<string, int>? aliasCounts = null;
        if (strategy == MergingStrategy.MergeByFieldPath && targetDefinition.OperationType == OperationType.Query
            && incomingQuery.FieldsInternal.Count > 1)
        {
            foreach (var field in incomingQuery.FieldsInternal.Values)
            {
                if (field._alias is null) continue;
                aliasCounts ??= new(StringComparer.Ordinal);
                aliasCounts[field.Name] = aliasCounts.GetValueOrDefault(field.Name) + 1;
            }
        }

        foreach (var (originalFieldKey, incomingField) in incomingQuery.FieldsInternal)
        {
            if (incomingField._alias is { } alias)
                fields = targetDefinition.FieldsForAlias(alias);
            switch (strategy)
            {
                case MergingStrategy.MergeByDefault:
                    var responseKey = GetDefaultResponseKey(targetDefinition, incomingField);
                    FieldBuilder.Include(fields, incomingField, responseKey);
                    queryMap.SetMapping(queryName, responseKey ?? originalFieldKey);
                    break;

                case MergingStrategy.NeverMerge:
                    AddFieldWithUniqueKey(targetDefinition, originalFieldKey, MarkAsNeverMerge(incomingField), queryMap, queryName);
                    break;

                case MergingStrategy.MergeByFieldPath:
                    var siblingAlias = aliasCounts?.GetValueOrDefault(incomingField.Name) > 1;
                    ApplyMergeByFieldPath(targetDefinition, originalFieldKey, incomingField, queryMap, queryName, siblingAlias);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(rootStrategy), $"Merging strategy {strategy} is not implemented");
            }
        }
    }

    private static string? GetDefaultResponseKey(QueryDefinition target, FieldDefinition incoming)
    {
        if (target.OperationType == OperationType.Mutation) return incoming._effectiveName;
        if (incoming._alias is not { } alias) return null;

        // Keep the first query alias addressable by the field name. Route subsequent
        // aliases by their response keys so the path fallback cannot merge them together.
        var fields = target.FieldsInternal;
        return FieldFactory.UseAliasAsRootKey(fields, target.OperationType, incoming.Name, alias) ? alias : null;
    }

    private static void ApplyMergeByFieldPath(
        QueryDefinition targetDefinition,
        string originalFieldKey,
        FieldDefinition incomingField,
        QueryMap queryMap,
        string queryName,
        bool siblingAlias)
    {
        var fields = targetDefinition.FieldsInternal;
        var mergeTarget = FindMergeTarget(targetDefinition, fields, incomingField, siblingAlias);

        if (mergeTarget == null)
        {
            AddFieldWithUniqueKey(targetDefinition, originalFieldKey, incomingField, queryMap, queryName);
            return;
        }

        try
        {
            // Mutate the existing field in place — we own the reference (we're about to overwrite the
            // dictionary entry with the same instance). Avoids cloning the entire subtree on every Include.
            FieldDefinitionExtensions.MergeFieldsInPlace(mergeTarget.Value.Field, incomingField);

            // The merge can change the target's deep fingerprint (new argument-bearing content
            // merged deeper into an already-significant subtree — see MergeFieldsInPlace's memo
            // invalidation). The fingerprint-bucketed index must be told explicitly: the field kept
            // its identity (same reference, same key) but may now belong under a different
            // fingerprint bucket, and nothing else would ever notice the move.
            targetDefinition.MergeIndex.ReindexFingerprint(fields, incomingField.Name, mergeTarget.Value.Key);
            queryMap.SetMapping(queryName, mergeTarget.Value.Key);
        }
        catch (QueryMergeException ex)
        {
            throw new QueryMergeException($"Cannot merge query '{queryName}' due to type conflicts in field '{incomingField.Name}'", ex);
        }
    }

    private static MergingStrategy GetEffectiveMergingStrategy(MergingStrategy rootStrategy, MergingStrategy childStrategy)
    {
        if (childStrategy == MergingStrategy.NeverMerge)
        {
            return MergingStrategy.NeverMerge;
        }

        return rootStrategy switch
        {
            MergingStrategy.NeverMerge => MergingStrategy.NeverMerge,
            MergingStrategy.MergeByDefault => childStrategy,
            _ => rootStrategy,
        };
    }

    private static void AddFieldWithUniqueKey(
        QueryDefinition targetDefinition,
        string originalFieldKey,
        FieldDefinition incomingField,
        QueryMap queryMap,
        string queryName)
    {
        var fields = targetDefinition.FieldsInternal;
        var mergeIndex = targetDefinition.MergeIndex;
        var uniqueKey = KeyGenerator.GenerateUniqueKey(mergeIndex, fields, incomingField._effectiveName);

        // Deep-clone so the target dictionary owns its subtree exclusively. Subsequent in-place
        // merges (MergeFieldsInPlace below) must not leak field additions back into the source
        // QueryBuilder that supplied incomingField.
        var fieldToAdd = incomingField.DeepClone();
        if (!string.Equals(uniqueKey, originalFieldKey, StringComparison.OrdinalIgnoreCase))
        {
            fieldToAdd = fieldToAdd with { Alias = uniqueKey };
        }

        fields[uniqueKey] = fieldToAdd;
        mergeIndex.IndexAdd(uniqueKey, fieldToAdd);
        queryMap.SetMapping(queryName, uniqueKey);
    }

    private static (string Key, FieldDefinition Field)? FindMergeTarget(
        QueryDefinition targetDefinition,
        Dictionary<string, FieldDefinition> existingFields,
        FieldDefinition incomingField,
        bool siblingAlias)
    {
        // A mutation's response key uniquely identifies a write. Looking in the name-based
        // fingerprint bucket would also match other aliases with identical arguments.
        if (targetDefinition.OperationType == OperationType.Mutation)
        {
            var key = incomingField._effectiveName;
            return existingFields.TryGetValue(key, out var target) && !target.IsNeverMerge
                && target.Name == incomingField.Name && FieldDefinitionExtensions.CanMergeFields(target, incomingField)
                ? (key, target) : null;
        }

        // Deep (subtree) fingerprint — strictly refines the old own-arguments-only fingerprint by
        // also folding in every descendant whose subtree carries an argument anywhere (see
        // FieldDefinitionExtensions.ComputeDeepFingerprint for the full conservatism proof). This is
        // what lets the production shape (a root field with zero arguments, whose only discriminator
        // is a filter several levels down) get bucketed correctly instead of every candidate
        // colliding into one fingerprint and falling through to a full CanMergeFields scan.
        var incomingFingerprint = FieldDefinitionExtensions.ComputeDeepFingerprint(incomingField);

        // Sub-bucketed by (Name, fingerprint): narrows the candidate set to just the handful of
        // existing fields that could actually match, instead of every field sharing incomingField's
        // Name (which is exactly what makes the production shape — N fragments, one shared root
        // Name, N distinct deep filters — quadratic under Name-only bucketing). The index
        // self-heals any entry whose live fingerprint has drifted since it was bucketed (see
        // FieldMergeIndex remarks), so this can never produce a false split: every candidate
        // returned here is confirmed, from its LIVE field, to share incomingFingerprint.
        var candidateKeys = targetDefinition.MergeIndex.GetMergeCandidatesByFingerprint(
            existingFields, incomingField.Name, incomingFingerprint);
        if (candidateKeys is null) return null;

        // Prefer the same response key only when the index offers a choice. Probing a root
        // from a different fingerprint bucket would needlessly enumerate its arguments.
        var responseKey = incomingField._effectiveName;
        if (candidateKeys.Count > 1 && existingFields.TryGetValue(responseKey, out var sameKey) &&
            !sameKey.IsNeverMerge && sameKey.Name == incomingField.Name && sameKey._effectiveName == responseKey &&
            FieldDefinitionExtensions.ComputeDeepFingerprint(sameKey) == incomingFingerprint &&
            FieldDefinitionExtensions.CanMergeFields(sameKey, incomingField))
        {
            return (responseKey, sameKey);
        }

        foreach (var key in candidateKeys)
        {
            if (!existingFields.TryGetValue(key, out var existingField))
                continue;

            if (existingField.IsNeverMerge || (siblingAlias && existingField._alias != incomingField._alias))
                continue;

            // CanMergeFields remains the sole source of truth — the fingerprint match above is a
            // conservative pre-filter only. A match does NOT prove equality (a hash collision costs
            // one extra, unmodified CanMergeFields call here; it is never treated as sufficient on
            // its own).
            if (FieldDefinitionExtensions.CanMergeFields(existingField, incomingField))
                return (key, existingField);
        }

        return null;
    }

    private static FieldDefinition MarkAsNeverMerge(FieldDefinition field)
        => field.IsNeverMerge ? field : field with { IsNeverMerge = true };
}
