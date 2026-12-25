using NGql.Core.Abstractions;

namespace NGql.Core.Features;

/// <summary>
/// Manages query name mappings and provides path resolution functionality.
/// Maps original query names to their merged definition names and handles path navigation.
/// </summary>
internal sealed class QueryMap
{
    private readonly Dictionary<string, string> _mappings = new();

    /// <summary>
    /// Sets a single query-name → field-key mapping.
    /// </summary>
    public void SetMapping(string queryName, string fieldKey) => _mappings[queryName] = fieldKey;

    internal void RenameRoot(string oldKey, string newKey)
    {
        foreach (var (name, key) in _mappings)
        {
            if (key == oldKey) _mappings[name] = newKey;
        }
    }

    /// <summary>
    /// Gets the mapped path for a query name or returns the original name if no mapping exists.
    /// </summary>
    /// <param name="queryName">The query name to look up</param>
    /// <returns>The mapped path or the original query name</returns>
    private string GetMappedPath(string queryName) => _mappings.GetValueOrDefault(queryName, queryName);

    /// <summary>
    /// Updates the QueryMap entry for the root query to point to its first field's alias/name.
    /// This is typically called after field modifications to maintain accurate mappings.
    /// </summary>
    /// <param name="definition">The query definition to update mapping for</param>
    public void UpdateRootMapping(QueryDefinition definition)
    {
        var fields = definition.FieldsInternal;
        if (fields.Count > 0)
        {
            // Keep existing root mapping if it exists and points to a valid field
            if (_mappings.TryGetValue(definition.Name, out var existingPath) &&
                fields.ContainsKey(existingPath))
            {
                return; // Keep the existing valid mapping
            }

            // If we don't have a valid mapping, use the first field. Iterate the concrete
            // dictionary via its struct enumerator; going through the read-only interface would
            // box the enumerator and allocate on every build.
            using var enumerator = fields.GetEnumerator();
            if (enumerator.MoveNext())
            {
                _mappings[definition.Name] = enumerator.Current.Value._effectiveName;
            }
        }
    }

    /// <summary>
    /// Gets the path segments to reach a specific node within a query.
    /// Uses the path index for O(1) lookup when available, falls back to DFS traversal.
    /// </summary>
    /// <param name="queryName">The name of the query to find the path for.</param>
    /// <param name="nodePath">The optional node path within the query (e.g., "edges.node").</param>
    /// <param name="queryDefinition">The query definition to search within</param>
    /// <param name="pathIndex">Optional path index for O(1) lookups (performance optimization)</param>
    /// <returns>An array of path segments to reach the specified node.</returns>
    internal string[] GetPathTo(
        string queryName,
        string? nodePath,
        QueryDefinition queryDefinition,
        Dictionary<string, Dictionary<string, string[]>>? pathIndex = null)
    {
        var rootPath = GetMappedPath(queryName);
        if (string.IsNullOrEmpty(rootPath)) return [];
        if (string.IsNullOrEmpty(nodePath)) return [rootPath];

        if (TryGetCachedPath(pathIndex, rootPath, nodePath, out var cached, out var perRoot))
        {
            return cached;
        }

        var rootField = FindRootField(queryDefinition, rootPath);
        var computedPath = rootField is null ? [rootPath] : BuildPathToNode(rootField, nodePath);

        CachePath(pathIndex, rootPath, nodePath, computedPath, perRoot);
        return computedPath;
    }

    private static bool TryGetCachedPath(
        Dictionary<string, Dictionary<string, string[]>>? pathIndex,
        string rootPath,
        string nodePath,
        out string[] cached,
        out Dictionary<string, string[]>? perRoot)
    {
        // QueryBuilder always passes a non-null _pathIndex; the parameter type allows null
        // for the GetPathTo overload that takes no path-index, but the caller in this file
        // never invokes TryGetCachedPath unless pathIndex is non-null in the GetPathTo wrapper.
        cached = [];
        perRoot = null;
        if (!pathIndex!.TryGetValue(rootPath, out perRoot)) return false;
        if (!perRoot.TryGetValue(nodePath, out var hit)) return false;
        cached = hit;
        return true;
    }

    private static void CachePath(
        Dictionary<string, Dictionary<string, string[]>>? pathIndex,
        string rootPath,
        string nodePath,
        string[] computedPath,
        Dictionary<string, string[]>? perRoot)
    {
        // QueryBuilder always passes a non-null pathIndex (see TryGetCachedPath comment).
        if (perRoot is null)
        {
            perRoot = new Dictionary<string, string[]>(StringComparer.Ordinal);
            pathIndex![rootPath] = perRoot;
        }
        perRoot[nodePath] = computedPath;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3267:Loops should be simplified using the \"Where\" LINQ method",
        Justification = "Runs on every GetPathTo cache miss — a plain foreach over Dictionary.Values uses the struct enumerator and avoids the FirstOrDefault closure + interface enumerator allocations.")]
    private static FieldDefinition? FindRootField(QueryDefinition queryDefinition, string rootPath)
    {
        if (queryDefinition.FieldsInternal.TryGetValue(rootPath, out var field))
        {
            return field;
        }

        if (queryDefinition.OperationType == OperationType.Mutation)
            return FindMutationRoot(queryDefinition.FieldsInternal, rootPath);

        foreach (var candidate in queryDefinition.FieldsInternal.Values)
        {
            if (string.Equals(candidate.Alias, rootPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Name, rootPath, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    // Each alias is a distinct write. A bare field name may stand in for an alias only
    // when there is exactly one matching write and no literal response key takes precedence.
    internal static FieldDefinition? FindMutationRoot(Dictionary<string, FieldDefinition> fields, ReadOnlySpan<char> segment)
    {
        FieldDefinition? byName = null;
        var ambiguous = false;
        foreach (var (key, field) in fields)
        {
            if (segment.SequenceEqual(key)) return field;
            if (!segment.SequenceEqual(field.Name)) continue;
            ambiguous = byName is not null;
            byName = field;
        }
        return ambiguous ? null : byName;
    }

    internal static string[] BuildPathToNode(FieldDefinition rootField, string nodePath)
    {
        var targetNode = GetTargetNodeName(nodePath);

        // Use List for efficient path building without allocations on each recursion
        var pathBuilder = new List<string>(capacity: 8) { rootField._effectiveName };

        if (FindPathToNodeOptimized(rootField, targetNode, pathBuilder))
        {
            // Remove the target node itself, keep only the path to it
            if (pathBuilder.Count > 1)
            {
                pathBuilder.RemoveAt(pathBuilder.Count - 1);
            }
            return pathBuilder.ToArray();
        }

        return [rootField._effectiveName];
    }

    private static ReadOnlySpan<char> GetTargetNodeName(string nodePath)
    {
        var nodePathSpan = nodePath.AsSpan();
        var lastDotIndex = nodePathSpan.LastIndexOf('.');

        return lastDotIndex == -1
            ? nodePathSpan
            : nodePathSpan[(lastDotIndex + 1)..];
    }

    /// <summary>
    /// Recursively searches for a target node and builds the path using a shared List.
    /// Uses backtracking to avoid allocating new arrays on each recursive call.
    /// </summary>
    /// <param name="field">The field to search within</param>
    /// <param name="targetNode">The target node name to find</param>
    /// <param name="pathBuilder">Shared list for building the path (modified in-place)</param>
    /// <returns>True if a target node was found, false otherwise</returns>
    private static bool FindPathToNodeOptimized(FieldDefinition field, ReadOnlySpan<char> targetNode, List<string> pathBuilder)
    {
        // Iterate _children directly via the lock-free zero-alloc AsSpan() — going through Fields.Values
        // would allocate a List wrapper on every recursion via the IReadOnlyDictionary.Values implementation.
        var children = field._children;
        if (children == null) return false;

        var span = children.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            var childField = span[i];
            var effectiveName = childField._effectiveName;

            var isMatch = targetNode.Equals(effectiveName.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                          (!ReferenceEquals(effectiveName, childField.Name) && targetNode.Equals(childField.Name.AsSpan(), StringComparison.OrdinalIgnoreCase));

            pathBuilder.Add(effectiveName);
            if (isMatch)
            {
                return true;
            }

            if (FindPathToNodeOptimized(childField, targetNode, pathBuilder))
            {
                return true;
            }

            // Backtrack: remove this field from the path since the target wasn't found here.
            pathBuilder.RemoveAt(pathBuilder.Count - 1);
        }

        return false;
    }
}
