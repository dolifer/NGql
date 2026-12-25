using NGql.Core.Features;

namespace NGql.Core.Abstractions;

// The operation's existing variable sink also tracks which declarations were automatically promoted.
// A caller may explicitly declare a variable before using it in a condition.
internal sealed class OperationVariables : SortedSet<Variable>
{
    private HashSet<Variable>? _promoted;
    private volatile bool _needsPruning;

    internal void Promote(Variable variable)
    {
        if (Add(variable)) (_promoted ??= []).Add(variable);
    }

    internal void MergeFrom(OperationVariables incoming)
    {
        foreach (var variable in incoming)
        {
            if (incoming._promoted?.Contains(variable) == true)
            {
                Promote(variable);
            }
            else
            {
                // An explicit declaration on either side must survive a later replacement.
                Add(variable);
                _promoted?.Remove(variable);
            }
        }
    }

    internal void MarkReplaced() => _needsPruning = _promoted is not null;

    // Wait until the selection tree is complete. During an OnType callback its directives
    // may still be attached to a temporary builder. Ordinary renders never walk the tree.
    internal void PruneUnused(QueryDefinition definition)
    {
        if (!_needsPruning) return;

        var promoted = _promoted!;
        lock (promoted)
        {
            if (!_needsPruning) return;
            // String condition overloads carry a placeholder type. Match references by name.
            var live = new SortedSet<Variable>(Comparer<Variable>.Create(
                static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)));
            PreserveExtensions.ExtractVariables(definition, live);
            promoted.RemoveWhere(variable => !live.Contains(variable) && Remove(variable));
            _needsPruning = false;
        }
    }
}
