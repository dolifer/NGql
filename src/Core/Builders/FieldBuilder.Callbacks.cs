using NGql.Core.Abstractions;
using NGql.Core.Extensions;

namespace NGql.Core.Builders;

public sealed partial class FieldBuilder
{
    // An alias may be supplied at any point during a callback. Attach the configured leaf only
    // after the callback returns so its arguments and children cannot leak into a different write.
    private QueryBuilder? _owner;
    private bool _configuring;
    private List<FieldBuilder>? _nestedCallbacks;

    internal static void Configure(QueryBuilder owner, string path, string type,
        SortedDictionary<string, object?>? arguments, Dictionary<string, object?>? metadata, Action<FieldBuilder> action)
    {
        var builder = PrepareField(owner, null, path, type, arguments, metadata);
        action(builder);
        if (builder._parent is null)
            builder.AttachRoot(owner);
        else
            builder.AttachChild();
        builder.Bind(owner);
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
                    ? Create(owner!.Definition.FieldsInternal, prefix.ToString(), Constants.ObjectFieldType, null, null,
                        variables, owner.Definition.OperationType)
                    : parent.ResolvePrefix(prefix);
                if (parent._fieldDefinition.ShouldConvertToObjectType())
                    parent._fieldDefinition.ChangeType(Constants.ObjectFieldType);
            }

            FieldFactory.ExtractNextSegment(trimmed[(dot + 1)..], out var leaf, out _);
            if (leaf.Name.IsEmpty) throw new ArgumentException("Field cannot be null or empty", nameof(path));
            name = leaf.Name.ToString();
            if (leaf.HasAlias) alias = leaf.Alias.ToString();
            type = leaf.HasParsedType ? leaf.ParsedType.ToString() : parsedType.ToString();
        }

        var parentPath = parent?._fieldDefinition.Path;
        var fullPath = string.IsNullOrEmpty(parentPath) ? name : $"{parentPath}.{name}";
        var field = Helpers.CreateFieldDefinition(name, type, alias, arguments, fullPath, metadata);
        return new FieldBuilder(field, parent, variables) { _configuring = true };
    }

    private FieldBuilder ResolvePrefix(ReadOnlySpan<char> path)
    {
        var field = FieldFactory.GetOrAddField(_fieldDefinition, path, Constants.ObjectFieldType,
            null, _fieldDefinition.Path);
        var parent = this;
        if (path.Contains('.'))
        {
            var chain = new List<FieldDefinition>();
            TryFindAncestors(_fieldDefinition, field, chain);
            for (var i = 1; i < chain.Count; i++) parent = new FieldBuilder(chain[i], parent);
        }
        return new FieldBuilder(field, parent);
    }

    private void AttachRoot(QueryBuilder owner)
    {
        var definition = owner.Definition;
        var fields = definition.FieldsInternal;
        var field = _fieldDefinition;
        var mutation = definition.OperationType == OperationType.Mutation;
        var key = field._alias is not null && FieldFactory.UseAliasAsRootKey(fields, definition.OperationType, field.Name, field._alias)
            ? field._alias : field.Name;
        if (key != field.Path) UpdatePath(field, key);
        if (!fields.TryGetValue(key, out var existing))
        {
            fields.Add(key, field);
            return;
        }

        if (!fields.Comparer.Equals(existing.Name, field.Name))
            throw new InvalidOperationException($"Response key '{key}' already belongs to '{existing.Name}'.");
        if (!mutation && field._alias is not null) owner.RenameRoot(existing, field._alias);
        MergeCallback(existing, field);
        _fieldDefinition = existing;
    }

    private void AttachChild()
    {
        var parent = _parent!._fieldDefinition;
        _fieldDefinition = AddOrMerge(parent, _fieldDefinition);
        ClearAncestorMergeMemos();
    }

    // A later merge at an ancestor can replace the callback's provisional child with a live
    // field. Reconnect retained builders once, after the outermost callback has been applied.
    private void Bind(QueryBuilder? owner)
    {
        _configuring = false;
        _owner = owner;
        if (_nestedCallbacks is null) return;
        foreach (var callback in _nestedCallbacks)
        {
            callback.RebindUnder(this);
            callback.Bind(owner);
        }
        _nestedCallbacks = null;
    }

    private void RebindUnder(FieldBuilder ancestor)
    {
        if (!ReferenceEquals(_parent, ancestor)) _parent!.RebindUnder(ancestor);
        var child = _fieldDefinition;
        _fieldDefinition = Helpers.FindByOrdinalNameAndAlias(_parent._fieldDefinition._children!, child.Name, child._alias) ?? child;
    }

    private FieldDefinition AddOrMerge(FieldDefinition parent, FieldDefinition child)
    {
        var children = parent._children ??= new FieldChildren();
        var existing = Helpers.FindByOrdinalNameAndAlias(children, child.Name, child._alias);
        if (existing is null)
        {
            children.Append(child);
            return child;
        }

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
