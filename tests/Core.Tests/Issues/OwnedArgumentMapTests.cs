using System;
using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using NGql.Core.Extensions;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class OwnedArgumentMapTests
{
    [Fact]
    public void SortedConstructor_LiveArgumentsMatchOwnedMapUntilCallerEditsThem()
    {
        var source = new SortedDictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Z"] = 2, ["a"] = 1,
        };
        var owned = new FieldDefinition("user", "String", null,
            new Dictionary<string, object?> { ["a"] = 1, ["Z"] = 2 });
        var borrowed = new FieldDefinition("user", "String", null, source);
        var query = new QueryDefinition("Q");
        query.FieldsInternal.Add("user", borrowed);
        var original = query.ComputeHash();

        borrowed.Arguments.Should().BeSameAs(source);
        FieldDefinitionExtensions.CanMergeFields(owned, borrowed).Should().BeTrue();
        FieldDefinitionExtensions.ComputeDeepFingerprint(owned)
            .Should().Be(FieldDefinitionExtensions.ComputeDeepFingerprint(borrowed));
        JsonSerializer.Serialize(owned).Should().Be(JsonSerializer.Serialize(borrowed));
        query.FieldsInternal["user"] = owned;
        query.ComputeHash().Should().Equal(original);

        query.FieldsInternal["user"] = borrowed;
        source["z"] = 3;
        query.ToString().Should().Contain("user(a:1, Z:3)");
        query.ComputeHash().Should().NotEqual(original);
        owned.Arguments["z"].Should().Be(2);
    }

    [Fact]
    public void ArgumentsAndDirectives_KeepOriginalCasingAndSortedOrder()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", u => u.Where("Z", 1).Where("a", 2).Where("z", 3)
                .Directive("limit", new Dictionary<string, object?> { ["Y"] = 4, ["b"] = 5 }));

        var field = query.Definition.Fields["user"];
        field.Arguments.Keys.Should().Equal("a", "Z");
        field.Arguments["z"].Should().Be(3);
        field.Directives[0].Arguments!.Keys.Should().Equal("b", "Y");
        query.ToString().Should().Contain("user(a:2, Z:3) @limit(b:5, Y:4)");
        JsonSerializer.Serialize(field.Arguments).Should().Be("{\"a\":2,\"Z\":3}");
    }

    [Fact]
    public void MergeByFieldPath_EquivalentMapsWithDifferentInsertionOrdersMerge()
    {
        var left = QueryBuilder.CreateDefaultBuilder("Left")
            .AddField("user", u => u.Where("Z", 2).Where("a", 1).IncludeIf("$flag").AddField("id"));
        var right = QueryBuilder.CreateDefaultBuilder("Right")
            .AddField("user", u => u.Where("A", 1).Where("z", 2).IncludeIf("$flag").AddField("name"));

        var result = QueryBuilder.CreateDefaultBuilder("Q", MergingStrategy.MergeByFieldPath)
            .Include(left).Include(right);

        result.Definition.Fields.Should().ContainSingle();
        result.Definition.Fields["user"].Fields.Keys.Should().BeEquivalentTo("id", "name");
        left.Definition.Fields["user"].Fields.Keys.Should().Equal("id");
    }
}
