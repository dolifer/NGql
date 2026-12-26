using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Abstractions;

public class SerializationTests
{
    [Fact]
    public void Serialize_PlainSelection_WritesEmptyCollectionsUnderOriginalNames()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("user.id");

        var json = JsonSerializer.Serialize(query.Definition);

        using var document = JsonDocument.Parse(json);
        var leaf = document.RootElement.GetProperty("fields").GetProperty("user")
            .GetProperty("fields").GetProperty("id");
        leaf.GetProperty("fields").GetRawText().Should().Be("{}");
        leaf.GetProperty("arguments").GetRawText().Should().Be("{}");
        leaf.GetProperty("metadata").GetRawText().Should().Be("{}");
        leaf.GetProperty("inlineFragments").GetRawText().Should().Be("{}");
        leaf.GetProperty("spreadFragments").GetRawText().Should().Be("[]");
        leaf.GetProperty("directives").GetRawText().Should().Be("[]");
    }

    [Fact]
    public void Serialize_EmptyOperation_PreservesWireFormat()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q");

        JsonSerializer.Serialize(query.Definition).Should().Be(
            """{"name":"Q","description":"","fields":{},"metadata":{},"namedFragments":{},"mergingStrategy":0}""");
    }

    [Fact]
    public void Serialize_ReadingEmptyMetadata_DoesNotChangeOutput()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("user.id");
        var before = JsonSerializer.Serialize(query.Definition);

        _ = query.Definition.Metadata;
        _ = query.Definition.Fields["user"].Metadata;

        JsonSerializer.Serialize(query.Definition).Should().Be(before);
    }

    [Fact]
    public void Serialize_PopulatedCollections_WritesEveryMember()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddFragment("Parts", "User", f => f.AddField("id").OnType("Admin", a => a.AddField("role")).SpreadFragment("More"))
            .AddFragment("More", "User", f => f.AddField("name"))
            .AddField("user", new Dictionary<string, object?> { ["id"] = 1 }, new Dictionary<string, object?> { ["owner"] = "a" })
            .AddField("viewer", v => v
                .Directive("cached")
                .SpreadFragment("Parts")
                .OnType("Admin", a => a.AddField("role").Directive("cached").SpreadFragment("More")
                    .OnType("Root", r => r.AddField("level"))))
            .WithMetadata(new Dictionary<string, object> { ["source"] = "test" });

        var json = JsonSerializer.Serialize(query.Definition);

        json.Should()
            .Contain("\"fields\"").And.Contain("\"arguments\"").And.Contain("\"metadata\"")
            .And.Contain("\"directives\"").And.Contain("\"inlineFragments\"")
            .And.Contain("\"spreadFragments\"").And.Contain("\"namedFragments\"")
            .And.Contain("\"level\"").And.Contain("\"source\"").And.Contain("\"owner\"");
    }
}
