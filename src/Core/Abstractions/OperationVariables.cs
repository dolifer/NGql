using NGql.Core.Features;

namespace NGql.Core.Abstractions;

// The operation's existing variable sink also tracks which declarations were automatically promoted.
// A caller may explicitly declare a variable before using it in a condition.
internal sealed class OperationVariables : SortedSet<Variable>
{
    // Keep the public Variable value type's ordering for ordinary declarations, but do not
    // collapse GraphQL names or type names that differ only by case.
    private static readonly DeclarationComparer DeclarationOrder = new();

    private sealed class DeclarationComparer : IComparer<Variable>, IEqualityComparer<Variable>
    {
        public int Compare(Variable a, Variable b)
        {
            var result = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            if (result == 0) result = StringComparer.Ordinal.Compare(a.Name, b.Name);
            return result != 0 ? result : StringComparer.Ordinal.Compare(a.Type, b.Type);
        }

        public bool Equals(Variable a, Variable b) => a.HasSameDeclaration(b);

        public int GetHashCode(Variable variable) => HashCode.Combine(variable.Name, variable.Type);
    }

    internal OperationVariables() : base(DeclarationOrder) { }

    // Reuse the argument's boxed Variable until a second promotion or a replacement
    // requires a private set. Explicit declarations belong only to the sorted set.
    private object? _promoted;
    private volatile bool _needsPruning;
    private int _openCallbacks;

    // A callback's selections are not reachable from the operation until it returns, so their
    // variables would look unused to a read made while it is still running.
    internal bool HasOpenCallback => Volatile.Read(ref _openCallbacks) != 0;

    internal void BeginCallback() => Interlocked.Increment(ref _openCallbacks);

    internal void EndCallback() => Interlocked.Decrement(ref _openCallbacks);

    internal void Promote(Variable variable, object? boxed = null)
    {
        if (!Add(variable)) return;

        if (_promoted is null)
            _promoted = boxed ?? variable;
        else
            GetPromotedSet().Add(variable);
    }

    private HashSet<Variable> GetPromotedSet()
    {
        if (_promoted is Variable single) _promoted = new HashSet<Variable>(DeclarationOrder) { single };
        return (HashSet<Variable>)_promoted!;
    }

    private bool IsPromoted(Variable variable) => _promoted is Variable single
        ? DeclarationOrder.Equals(single, variable)
        : _promoted is HashSet<Variable> set && set.Contains(variable);

    internal void MergeFrom(OperationVariables incoming)
    {
        foreach (var variable in incoming)
        {
            if (incoming.IsPromoted(variable))
            {
                Promote(variable);
            }
            else
            {
                // An explicit declaration on either side must survive a later replacement.
                Add(variable);
                if (_promoted is HashSet<Variable> set) set.Remove(variable);
                else if (_promoted is Variable single && DeclarationOrder.Equals(single, variable)) _promoted = null;
            }
        }
    }

    // Expand during the edit so concurrent readers synchronize on a stable, private set.
    internal void MarkReplaced() => _needsPruning = _promoted is not null && GetPromotedSet().Count > 0;

    // Wait until the selection tree is complete. During an OnType callback its directives
    // may still be attached to a temporary builder. Ordinary renders never walk the tree.
    internal void PruneUnused(QueryDefinition definition)
    {
        if (!_needsPruning || HasOpenCallback) return;
        var promoted = (HashSet<Variable>)_promoted!;
        lock (promoted)
        {
            if (!_needsPruning) return;
            RemoveUnused(definition, promoted);
            _needsPruning = false;
        }
    }

    // Keep the RemoveWhere closure off the common path for unchanged declarations.
    private void RemoveUnused(QueryDefinition definition, HashSet<Variable> promoted)
    {
        var live = new LiveReferences();
        PreserveExtensions.ExtractVariables(definition, live);
        live.ResolveConditions(this);
        promoted.RemoveWhere(variable => !live.Contains(variable) && Remove(variable));
    }

    // IncludeIf(string) and SkipIf(string) contain a placeholder Boolean! type. Reuse the
    // actual declaration for bare references, preferring any live typed use of the same name.
    internal sealed class LiveReferences() : SortedSet<Variable>(DeclarationOrder)
    {
        private HashSet<string>? _conditions;

        internal void AddCondition(string name) => (_conditions ??= new(StringComparer.Ordinal)).Add(name);

        internal void ResolveConditions(OperationVariables declarations)
        {
            if (_conditions is null) return;
            foreach (var variable in this) _conditions.Remove(variable.Name);
            UnionWith(declarations.Where(variable => _conditions.Contains(variable.Name)));
        }
    }
}
