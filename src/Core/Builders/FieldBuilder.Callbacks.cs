using NGql.Core.Abstractions;
using NGql.Core.Extensions;

namespace NGql.Core.Builders;

public sealed partial class FieldBuilder
{
    // An alias may be supplied at any point during a callback. Attach the configured leaf only
    // after the callback returns so its arguments and children cannot leak into a different write.
    private QueryBuilder? _owner;
    private bool _configuring;
    private FieldBuilder? _nestedCallbacks;
    private FieldBuilder? _nextCallback;

    // Bare root callbacks often extend an existing field. Keep their first child inline until
    // the action completes, avoiding a temporary parent, merge tracker and child collection.
    // Any access to Current (including Build, Where or WithAlias) first materializes an isolated
    // parent, so a callback cannot change a previous selection before choosing its final alias.
    private readonly string? _rootName;
    private FieldDefinition? _pendingChild;

    private FieldBuilder(string rootName, OperationVariables variables)
    {
        _rootName = rootName;
        _variableSink = variables;
        _configuring = true;
    }

    private FieldDefinition MaterializeRoot()
    {
        var root = new FieldDefinition(_rootName!) { Path = _rootName! };
        root.EnsureMergeMemoTracker();
        if (_pendingChild is not null)
        {
            root._children = new FieldChildren();
            root._children.Append(_pendingChild);
            _pendingChild = null;
        }
        return _field = root;
    }

    internal static void Configure(QueryBuilder owner, string path, string type,
        SortedDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, Action<FieldBuilder> action)
    {
        var variables = owner.Definition.VariableSink;
        var builder = arguments is null && metadata is null && type == Constants.DefaultFieldType && path.AsSpan().IsSimpleField()
            ? new FieldBuilder(path, variables)
            : PrepareField(owner, null, path, type, arguments, metadata);
        variables.BeginCallback();
        try
        {
            if (arguments is { Count: > 0 }) Helpers.ExtractVariablesFromValue(arguments, variables);
            action(builder);
            if (builder._parent is null)
                builder.AttachRoot(owner);
            else
                builder.AttachChild();
            builder.Bind(owner);
        }
        catch
        {
            // Pending selections were never attached. Reconcile their promotions on the next read.
            variables.MarkReplaced();
            throw;
        }
        finally
        {
            variables.EndCallback();
        }
    }

    private static FieldBuilder PrepareField(QueryBuilder? owner, FieldBuilder? parent, string path, string type,
        IDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata)
    {
        var variables = owner?.Definition.VariableSink ?? parent?._variableSink;
        var name = path;
        string? alias = null;
        if (!path.AsSpan().IsSimpleField())
        {
            var trimmed = Helpers.ParseFieldTypeFromPath(path.AsSpan(), type, out var parsedType);
            var dot = trimmed.LastIndexOf('.');
            var prefix = trimmed[..(dot + 1)].TrimEndDotsAndSpaces();
            if (!prefix.IsEmpty)
            {
                parent = parent is null
                    ? Create(owner!.Definition.FieldsForPath(path), prefix.ToString(), Constants.ObjectFieldType, null, null,
                        variables, owner.Definition.OperationType)
                    : parent.ResolvePrefix(prefix);
                if (parent.Current.ShouldConvertToObjectType())
                    parent.Current.ChangeType(Constants.ObjectFieldType);
            }

            FieldFactory.ExtractNextSegment(trimmed[(dot + 1)..], out var leaf, out _);
            if (leaf.Name.IsEmpty) throw new ArgumentException("Field cannot be null or empty", nameof(path));
            name = leaf.Name.ToString();
            if (leaf.HasAlias) alias = leaf.Alias.ToString();
            type = leaf.HasParsedType ? leaf.ParsedType.ToString() : parsedType.ToString();
        }

        var parentPath = parent?.Current.Path;
        var fullPath = string.IsNullOrEmpty(parentPath) ? name : $"{parentPath}.{name}";
        var field = Helpers.CreateFieldDefinition(name, type, alias, arguments, fullPath, metadata);
        return new FieldBuilder(field, parent, variables) { _configuring = true };
    }

    private FieldBuilder ResolvePrefix(ReadOnlySpan<char> path)
    {
        var field = FieldFactory.GetOrAddField(Current, path, Constants.ObjectFieldType,
            null, Current.Path);
        var parent = this;
        if (path.Contains('.'))
        {
            var chain = new List<FieldDefinition>();
            TryFindAncestors(Current, field, chain);
            for (var i = 1; i < chain.Count; i++) parent = new FieldBuilder(chain[i], parent);
        }
        return new FieldBuilder(field, parent);
    }

    private void AttachRoot(QueryBuilder owner)
    {
        var definition = owner.Definition;
        var fields = _field?._alias is { } alias ? definition.FieldsForAlias(alias) : definition.FieldsInternal;
        if (_field is null)
        {
            if (!fields.TryGetValue(_rootName!, out var root))
            {
                fields.Add(_rootName!, MaterializeRoot());
                return;
            }
            EnsureCanMergeRoot(definition.OperationType, fields, root, _rootName!, _rootName!, null);
            root.EnsureMergeMemoTracker();
            if (_pendingChild is not null)
            {
                AddOrMerge(root, _pendingChild);
                root.ClearMergeMemo();
                _pendingChild = null;
            }
            _field = root;
            return;
        }
        var field = _field;
        var mutation = definition.OperationType == OperationType.Mutation;
        if (field._alias is not null) FieldFactory.EnsureAliasIsFree(fields, field.Name, field._alias, definition.OperationType);
        var key = field._alias is not null && FieldFactory.UseAliasAsRootKey(fields, definition.OperationType, field.Name, field._alias)
            ? field._alias : field.Name;
        if (key != field.Path) UpdatePath(field, key);
        if (!fields.TryGetValue(key, out var existing))
        {
            fields.Add(key, field);
            return;
        }

        EnsureCanMergeRoot(definition.OperationType, fields, existing, key, field.Name, field._alias);
        if (!mutation && field._alias is not null) owner.RenameRoot(existing, field._alias);
        MergeCallback(existing, field);
        Current = existing;
    }

    // An unaliased query selection may address an existing root by its response key (e.g. an
    // auto-alias). Mutation calls execute separately, so theirs must name the field itself.
    private static void EnsureCanMergeRoot(OperationType operation, Dictionary<string, FieldDefinition> fields,
        FieldDefinition existing, string key, string name, string? alias)
    {
        if (fields.Comparer.Equals(existing.Name, name)) return;
        if (operation != OperationType.Mutation && alias is null &&
            fields.Comparer.Equals(existing._effectiveName, name)) return;
        throw FieldFactory.ResponseKeyConflict(key, existing.Name);
    }

    private void AttachChild()
    {
        var parent = _parent!.Current;
        Current = AddOrMerge(parent, Current);
        ClearAncestorMergeMemos();
    }

    // A later merge at an ancestor can replace the callback's provisional child with a live
    // field. Reconnect retained builders once, after the outermost callback has been applied.
    private void Bind(QueryBuilder? owner)
    {
        _configuring = false;
        _owner = owner;
        while (_nestedCallbacks is { } callback)
        {
            _nestedCallbacks = callback._nextCallback;
            callback._nextCallback = null;
            callback.RebindUnder(this);
            callback.Bind(owner);
        }
    }

    private void RebindUnder(FieldBuilder ancestor)
    {
        if (!ReferenceEquals(_parent, ancestor)) _parent!.RebindUnder(ancestor);
        var child = Current;
        Current = FindMergeTarget(_parent.Current._children!, child) ?? child;
    }

    // Mirrors path-based AddField: a node with a selection set routes by name, a leaf by name and alias.
    private static FieldDefinition? FindMergeTarget(FieldChildren children, FieldDefinition child)
        => child._alias is null && child._children is { Count: > 0 }
            ? FieldFactory.FindChildForSelection(children, child.Name, default) ?? children.Find(child.Name)
            : FieldFactory.FindChildForSelection(children, child.Name, child._alias);

    private FieldDefinition AddOrMerge(FieldDefinition parent, FieldDefinition child)
    {
        var children = parent._children ??= new FieldChildren();
        var existing = FindMergeTarget(children, child);
        if (existing is null)
        {
            children.Append(child);
            return child;
        }

        existing._alias ??= child._alias;
        MergeCallback(existing, child);
        return existing;
    }

    // Both trees belong to this operation. Retain existing field references and attach new
    // children directly so builders captured by callbacks keep updating the operation.
    private void MergeCallback(FieldDefinition existing, FieldDefinition incoming)
    {
        if (_variableSink is OperationVariables variables) variables.MarkReplaced();
        if (incoming._arguments is { Count: > 0 } args)
        {
            if (existing._arguments is null) existing._arguments = args;
            else existing.MergeFieldArgumentsInPlace(args);
        }
        if (incoming._metadata is { Count: > 0 })
            existing.Metadata = Helpers.MergeNullableMetadata(existing._metadata, incoming._metadata);
        if (incoming._type != Constants.DefaultFieldType) existing.ChangeType(incoming._type);
        if (incoming._children is { } children)
        {
            foreach (var child in children.AsSpan()) AddOrMerge(existing, child);
        }
        FieldDefinitionExtensions.MergeFragmentState(existing, incoming);
        existing.ClearMergeMemo();
    }

    internal static void UpdatePath(FieldDefinition field, string path)
    {
        field.Path = path;
        if (field._children is null) return;
        foreach (var child in field._children.AsSpan()) UpdatePath(child, $"{path}.{child.Name}");
    }
}
