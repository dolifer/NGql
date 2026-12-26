using System.Linq.Expressions;
using NGql.Core.Extensions;
using NGql.Core.Features;

namespace NGql.Core.Builders;

/// <summary>
/// Builds a derived <see cref="QueryBuilder"/> that contains only a chosen subset of an
/// existing query's fields.
/// </summary>
/// <remarks>
/// Use <see cref="Create(QueryBuilder)"/> to start, accumulate paths via <see cref="Preserve(string[])"/>
/// or <see cref="PreserveFromExpression{T}(Expression{Func{T, bool}}, string?)"/>, then call
/// <see cref="Build"/> to materialize the trimmed query. The source builder is never mutated.
/// <para>
/// Typical use: role-based field filtering — start from a "full" query and emit a smaller
/// projection per caller without re-building from scratch.
/// </para>
/// </remarks>
public sealed class PreservationBuilder
{
    private readonly QueryBuilder _sourceQuery;
    private readonly HashSet<string> _pathsToPreserve;
    private int _pathLookupVersion;
    private Dictionary<(string NodePath, string Root), ResolvedNode>? _nodes;
    private int _minimumAddedPathLength = int.MaxValue;
#if !NET9_0_OR_GREATER
    // .NET 8 has no span lookup on HashSet<string>. Probing these hashes first means a prefix
    // string is only allocated when a stored path can actually match it.
    private readonly HashSet<int> _pathHashes = new();
#endif

    private PreservationBuilder(QueryBuilder sourceQuery)
    {
        _sourceQuery = sourceQuery ?? throw new ArgumentNullException(nameof(sourceQuery));
        // Even the first alias can differ only in case from a sibling stored under its name.
        var fields = sourceQuery.Definition.FieldsInternal;
        var exactRoots = sourceQuery.Definition.OperationType == OperationType.Mutation ||
            fields.Comparer is Abstractions.QueryKeyComparer ||
            (fields.Count > 1 && HasCaseDistinctAliases(fields));
        _pathsToPreserve = new HashSet<string>(exactRoots ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    }

    private static bool HasCaseDistinctAliases(Dictionary<string, Abstractions.FieldDefinition> fields)
    {
        HashSet<string>? aliases = null;
        foreach (var field in fields.Values)
        {
            if (field._alias is not { } alias) continue;
            aliases ??= new(StringComparer.OrdinalIgnoreCase);
            if (!aliases.Add(alias)) return true;
        }
        return false;
    }

    /// <summary>Creates a new <see cref="PreservationBuilder"/> over <paramref name="query"/>.</summary>
    /// <param name="query">The source query to project from. Not mutated.</param>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    public static PreservationBuilder Create(QueryBuilder query) => new(query);

    /// <summary>
    /// Adds dotted field paths to the preservation set. When a more-specific child path is
    /// added, any previously-added parent paths are dropped automatically (you don't end up
    /// preserving both <c>user</c> and <c>user.name</c> — only the more specific wins).
    /// </summary>
    /// <param name="fieldPaths">Dot-separated field paths to preserve. Null/whitespace entries are skipped.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder Preserve(params string[]? fieldPaths)
    {
        if (fieldPaths == null || fieldPaths.Length == 0) return this;

        foreach (var path in fieldPaths)
        {
            PreserveOne(path);
        }

        return this;
    }

    /// <summary>
    /// Adds a single dotted field path to the preservation set, pruning any previously-added
    /// parent paths that <paramref name="path"/> is a more specific descendant of. This is the
    /// per-path body shared by <see cref="Preserve(string[])"/> and the internal single-path
    /// call sites in <see cref="PreserveAtPathForRoot"/>, so those sites don't need to allocate
    /// a single-element <c>params string[]</c> just to add one path.
    /// </summary>
    /// <param name="path">Dot-separated field path to preserve. Null/whitespace is a no-op.</param>
    private void PreserveOne(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        var remaining = path.AsSpan();
        while (_pathsToPreserve.Count > 0)
        {
            var dot = remaining.LastIndexOf('.');
            if (dot < _minimumAddedPathLength) break;

            remaining = remaining[..dot];
#if NET9_0_OR_GREATER
            _pathsToPreserve.GetAlternateLookup<ReadOnlySpan<char>>().Remove(remaining);
#else
            if (_pathHashes.Contains(string.GetHashCode(remaining, StringComparison.OrdinalIgnoreCase)))
            {
                _pathsToPreserve.Remove(remaining.ToString());
            }
#endif
        }

        _pathsToPreserve.Add(path);
#if !NET9_0_OR_GREATER
        _pathHashes.Add(string.GetHashCode(path.AsSpan(), StringComparison.OrdinalIgnoreCase));
#endif
        _minimumAddedPathLength = Math.Min(_minimumAddedPathLength, path.Length);
    }

    /// <summary>
    /// Preserves <paramref name="fieldPath"/> within the subtree at <paramref name="nodePath"/>.
    /// Useful when the same field name appears multiple times in the tree and you want to
    /// scope the preservation to one specific parent.
    /// </summary>
    /// <remarks>
    /// <paramref name="nodePath"/> is resolved relative to every root in the source query — it
    /// is attempted under each root in turn, and the preservation applies wherever it resolves.
    /// A dotted <paramref name="nodePath"/> is not interpreted as "first segment = root name";
    /// it is simply a relative path searched under each root independently. Callers who need to
    /// scope preservation to exactly one named root — and get a clean no-op instead of touching
    /// any other root when it doesn't resolve there — should use
    /// <see cref="PreserveAtPathInRoot(string, string, string)"/> instead.
    /// </remarks>
    /// <param name="fieldPath">Field name (or dotted relative path) inside the node.</param>
    /// <param name="nodePath">Dotted path identifying which parent node to scope to, resolved under every root.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder PreserveAtPath(string fieldPath, string nodePath)
    {
        foreach (var rootField in _sourceQuery.Definition.FieldsInternal.Values)
            PreserveAtPathForRoot(rootField, fieldPath, nodePath);
        return this;
    }

    /// <summary>
    /// Preserves <paramref name="fieldPath"/> within the subtree at <paramref name="nodePath"/>,
    /// scoped exclusively to the query root named <paramref name="root"/>.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="PreserveAtPath(string, string)"/>, this never falls back to searching
    /// other roots. Mutation response keys are case-sensitive. Other operations match the
    /// alias or name case-insensitively. If <paramref name="root"/> does not name an existing
    /// root, or <paramref name="nodePath"/> does not resolve under it, the call is a no-op —
    /// no other root is touched and nothing is retargeted.
    /// </remarks>
    /// <param name="fieldPath">Field name (or dotted relative path) inside the node.</param>
    /// <param name="nodePath">Dotted path identifying which parent node to scope to, resolved under <paramref name="root"/> only.</param>
    /// <param name="root">Alias-or-name of the single query root to scope preservation to.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder PreserveAtPathInRoot(string fieldPath, string nodePath, string root)
    {
        if (string.IsNullOrWhiteSpace(fieldPath) || string.IsNullOrWhiteSpace(nodePath) || string.IsNullOrWhiteSpace(root))
        {
            return this;
        }

        var roots = _sourceQuery.Definition.FieldsInternal;
        var rootField = _sourceQuery.Definition.OperationType == OperationType.Mutation
            ? roots.GetValueOrDefault(root)
            : FindQueryRoot(roots, root);
        if (rootField is not null && string.Equals(rootField._effectiveName, root, StringComparison.OrdinalIgnoreCase))
            PreserveAtPathForRoot(rootField, fieldPath, nodePath);

        return this;
    }

    // Only a response key can match the requested scope. Iterate the concrete collection to
    // avoid boxing on every request, preferring exact matches over a case-insensitive fallback.
    private static Abstractions.FieldDefinition? FindQueryRoot(Dictionary<string, Abstractions.FieldDefinition> roots, string root)
    {
        if (roots.TryGetValue(root, out var direct) && direct._effectiveName == root) return direct;

        Abstractions.FieldDefinition? fallback = null;
        foreach (var field in roots.Values)
        {
            if (field._effectiveName == root) return field;
            if (fallback is null && string.Equals(field._effectiveName, root, StringComparison.OrdinalIgnoreCase))
                fallback = field;
        }
        return fallback;
    }

    private void PreserveAtPathForRoot(Abstractions.FieldDefinition root, string fieldPath, string nodePath)
    {
        var version = _sourceQuery.Definition.PathLookupVersion;
        if (_pathLookupVersion != version)
        {
            _nodes?.Clear();
            _pathLookupVersion = version;
        }

        // Both overloads select actual roots before consulting this cache. Ordinal keys keep
        // case-distinct aliases separate, and a replacement root requires fresh resolution.
        var key = (nodePath, root._effectiveName);
        _nodes ??= new();
        if (!_nodes.TryGetValue(key, out var node) || !ReferenceEquals(node.Root, root))
        {
            node = ResolveNode(root, nodePath);
            if (node is null) return;
            _nodes[key] = node;
        }

        // Cache resolution only: a parent may have been added again and must be pruned again.
        if (node.Resolve(fieldPath) is { } path)
            PreserveOne(path);
    }

    private ResolvedNode? ResolveNode(Abstractions.FieldDefinition root, string nodePath)
    {
        // A response key can also be another field's storage key or an included operation's
        // name. Navigate directly from the selected root in these ambiguous cases.
        var rootName = root._effectiveName;
        var pathToNode = _sourceQuery.Definition.OperationType == OperationType.Mutation
            ? QueryMap.BuildPathToNode(root, nodePath)
            : _sourceQuery.GetPathTo(rootName, nodePath);
        if (pathToNode.Length == 0 || pathToNode[0] != rootName)
            pathToNode = QueryMap.BuildPathToNode(root, nodePath);
        var lastSegment = nodePath[(nodePath.LastIndexOf('.') + 1)..];
        var fullNodePath = JoinPath(pathToNode, lastSegment);
        var nodeField = QueryDefinitionExtensions.NavigatePath(root.Fields, fullNodePath.AsSpan(rootName.Length + 1), out _);
        return nodeField is { HasFields: true } ? new ResolvedNode(root, fullNodePath, nodeField.Fields) : null;
    }

    private sealed class ResolvedNode(Abstractions.FieldDefinition root, string path, IReadOnlyDictionary<string, Abstractions.FieldDefinition> fields)
    {
        private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
        public Abstractions.FieldDefinition Root { get; } = root;

        public string? Resolve(string fieldPath)
        {
            if (_paths.TryGetValue(fieldPath, out var resolved)) return resolved;

            if (fieldPath.Contains('.'))
                QueryDefinitionExtensions.NavigatePath(fields, fieldPath.AsSpan(), out resolved, path);
            else if (PreserveExtensions.FindFieldByNameOrAlias(fields, fieldPath.AsSpan()) is { } match)
                resolved = string.Concat(path, ".", match.Key);

            // Do not retain misses across sparse roots or edits via a shared field definition.
            if (resolved is not null) _paths.Add(fieldPath, resolved);
            return resolved;
        }
    }

    /// <summary>
    /// Builds <c>{segments[0]}.{segments[1]}...{segments[N-1]}.{tail}</c> in a single allocation —
    /// replaces the prior <c>string.Join + "." + tail</c> two-step.
    /// </summary>
    private static string JoinPath(string[] segments, string tail)
    {
        var totalLength = tail.Length + segments.Length; // dots between segments + before tail
        for (int i = 0; i < segments.Length; i++) totalLength += segments[i].Length;

        return string.Create(totalLength, (segments, tail), static (span, st) =>
        {
            var pos = 0;
            for (int i = 0; i < st.segments.Length; i++)
            {
                var seg = st.segments[i].AsSpan();
                seg.CopyTo(span[pos..]);
                pos += seg.Length;
                span[pos++] = '.';
            }
            st.tail.AsSpan().CopyTo(span[pos..]);
        });
    }

    /// <summary>
    /// Preserves every field touched by the predicate <paramref name="expression"/>. The
    /// expression is walked (not executed) to collect member access chains; comparisons,
    /// logical operators, ternaries, null-coalescing, and LINQ method calls (<c>Any</c>,
    /// <c>Where</c>, <c>First</c>) are all supported.
    /// </summary>
    /// <typeparam name="T">CLR type whose property hierarchy mirrors the query tree.</typeparam>
    /// <param name="expression">Predicate expression whose member access chains identify fields to preserve.</param>
    /// <param name="nodePath">Optional dotted path to scope preservation to a specific subtree.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder PreserveFromExpression<T>(Expression<Func<T, bool>> expression, string? nodePath = null)
        => PreserveFromExpressionCore(expression, nodePath, null, typeof(T), null);

    /// <summary>
    /// Same as <see cref="PreserveFromExpression{T}(Expression{Func{T, bool}}, string?)"/>
    /// but adds a <paramref name="localMap"/> that translates expression parameter names
    /// to relative dotted paths inside <paramref name="nodePath"/>'s subtree. Useful when
    /// the predicate references multiple sibling fields.
    /// </summary>
    /// <param name="expression">Predicate expression.</param>
    /// <param name="nodePath">Dotted path to scope preservation to.</param>
    /// <param name="localMap">Map of expression-parameter name to relative path segments.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder PreserveFromExpression<T>(Expression<Func<T, bool>> expression, string nodePath, Dictionary<string, string[]> localMap)
        => PreserveFromExpressionCore(expression, nodePath, localMap, typeof(T), null);

    /// <summary>
    /// Untyped overload of <see cref="PreserveFromExpression{T}(Expression{Func{T, bool}}, string?)"/>.
    /// Useful when the predicate is constructed dynamically (e.g. via DynamicExpresso) and
    /// you don't have a compile-time <c>T</c>.
    /// </summary>
    /// <param name="expression">Lambda expression whose body is walked for member-access chains.</param>
    /// <param name="nodePath">Optional dotted path to scope preservation to.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder PreserveFromExpression(Expression expression, string? nodePath = null)
        => PreserveFromExpressionCore(expression, nodePath, null, InferTypeFromLambda(expression), null);

    /// <summary>Untyped overload accepting a parameter-name-to-path <paramref name="localMap"/>.</summary>
    /// <param name="expression">Lambda expression.</param>
    /// <param name="nodePath">Dotted path to scope preservation to.</param>
    /// <param name="localMap">Map of expression-parameter name to relative path segments.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder PreserveFromExpression(Expression expression, string nodePath, Dictionary<string, string[]> localMap)
        => PreserveFromExpressionCore(expression, nodePath, localMap, InferTypeFromLambda(expression), null);

    /// <summary>
    /// Untyped overload that, in addition to expression-derived paths, unconditionally
    /// preserves <paramref name="alwaysPreserveFields"/> at <paramref name="nodePath"/> —
    /// useful for IDs and tracking columns that callers always want regardless of predicate.
    /// </summary>
    /// <param name="expression">Lambda expression.</param>
    /// <param name="nodePath">Dotted path to scope preservation to.</param>
    /// <param name="localMap">Map of expression-parameter name to relative path segments.</param>
    /// <param name="alwaysPreserveFields">Field names always added under <paramref name="nodePath"/>.</param>
    /// <returns>This builder, for chaining.</returns>
    public PreservationBuilder PreserveFromExpression(Expression expression, string nodePath, Dictionary<string, string[]> localMap, params string[] alwaysPreserveFields)
        => PreserveFromExpressionCore(expression, nodePath, localMap, InferTypeFromLambda(expression), alwaysPreserveFields);

    /// <summary>
    /// Materializes a new <see cref="QueryBuilder"/> containing only the accumulated
    /// preserved paths. Returns the source builder unchanged when no paths were added.
    /// The source builder is never mutated.
    /// </summary>
    /// <returns>A new builder containing the preserved subset, or the source if no paths were added.</returns>
    public QueryBuilder Build()
        => _pathsToPreserve.Count == 0
            ? _sourceQuery
            : _sourceQuery.Preserve(_pathsToPreserve.ToArray());

    private static Type? InferTypeFromLambda(Expression expression)
        => expression is LambdaExpression lambda && lambda.Parameters.Count > 0
            ? lambda.Parameters[0].Type
            : null;

    private PreservationBuilder PreserveFromExpressionCore(
        Expression expression,
        string? nodePath,
        Dictionary<string, string[]>? localMap,
        Type? parameterType,
        string[]? alwaysPreserveFields)
    {
        var processor = new ExpressionPreservationProcessor(_sourceQuery, PreserveOne);
        processor.ProcessExpression(expression, nodePath, localMap, parameterType, alwaysPreserveFields);
        return this;
    }
}
