using NGql.Core.Features;

namespace NGql.Core.Abstractions;

// The operation's existing variable sink also tracks which declarations were automatically promoted.
// A caller may explicitly declare a variable before using it in a condition.
internal sealed class OperationVariables : SortedSet<Variable>
{
    // Reuse the argument's boxed Variable until a second promotion or a replacement
    // requires a private set. Explicit declarations belong only to the sorted set.
    private object? _promoted;
    private volatile bool _needsPruning;
    private int _openCallbacks;

    // A callback's selections are not reachable from the operation until it returns, so their
    // variables would look unused to a read made while it is still running.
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
        if (_promoted is Variable single) _promoted = new HashSet<Variable> { single };
        return (HashSet<Variable>)_promoted!;
    }

    private bool IsPromoted(Variable variable) => _promoted is Variable single
        ? single == variable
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
                else if (_promoted is Variable single && single == variable) _promoted = null;
            }
        }
    }

    // Expand during the edit so concurrent readers synchronize on a stable, private set.
    internal void MarkReplaced() => _needsPruning = _promoted is not null && GetPromotedSet().Count > 0;

    // Wait until the selection tree is complete. During an OnType callback its directives
    // may still be attached to a temporary builder. Ordinary renders never walk the tree.
    internal void PruneUnused(QueryDefinition definition)
    {
        if (!_needsPruning || Volatile.Read(ref _openCallbacks) != 0) return;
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
        // String condition overloads carry a placeholder type. Match references by name.
        var live = new SortedSet<Variable>(Comparer<Variable>.Create(
            static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)));
        PreserveExtensions.ExtractVariables(definition, live);
        promoted.RemoveWhere(variable => !live.Contains(variable) && Remove(variable));
    }
}
