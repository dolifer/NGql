using System.Collections;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.IntegrationTests;

// Generate this in a consumer assembly without access to Core's internal members.
[JsonSerializable(typeof(QueryDefinition))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
internal partial class ConsumerJsonContext : JsonSerializerContext { }

public class QueryJsonContractTests
{
    [Fact]
    public void MutationFields_ExposeAnOrderedReadOnlyDictionary()
    {
        IReadOnlyDictionary<string, FieldDefinition> fields = QueryBuilder.CreateMutationBuilder("M")
            .AddField("first:archivePost.id")
            .AddField("second:archivePost.title")
            .AddField("final:publishPost.id").Definition.Fields;

        fields.Count.Should().Be(3);
        fields.Values.Should().Equal(fields["first"], fields["second"], fields["final"]);
        Assert.Throws<KeyNotFoundException>(() => fields["missing"]);

        var entries = new List<KeyValuePair<string, FieldDefinition>>();
        foreach (KeyValuePair<string, FieldDefinition> entry in (IEnumerable)fields)
            entries.Add(entry);

        entries.Should().Equal(
            new KeyValuePair<string, FieldDefinition>("first", fields["first"]),
            new KeyValuePair<string, FieldDefinition>("second", fields["second"]),
            new KeyValuePair<string, FieldDefinition>("publishPost", fields["final"]));
    }

    [Fact]
    public void SingleMutationAlias_PreservesFieldNameOnWireAndSupportsBothLookups()
    {
        var model = QueryBuilder.CreateMutationBuilder("M")
            .AddField("first:archivePost.id").Definition;

        var generated = JsonSerializer.Serialize(model, ConsumerJsonContext.Default.QueryDefinition);

        generated.Should().Be(JsonSerializer.Serialize(model));
        using var document = JsonDocument.Parse(generated);
        var fields = document.RootElement.GetProperty("fields");
        fields.EnumerateObject().Should().ContainSingle();
        fields.GetProperty("archivePost").GetProperty("alias").GetString().Should().Be("first");
        model.Fields["first"].Should().BeSameAs(model.Fields["archivePost"]);
    }

    [Fact]
    public void RepeatedMutationAliases_SerializeEachSelectionUnderItsOwnKey()
    {
        var model = QueryBuilder.CreateMutationBuilder("M")
            .AddField("first:archivePost.id")
            .AddField("archivePost", f => f.WithAlias("First").AddField("title")).Definition;

        var generated = JsonSerializer.Serialize(model, ConsumerJsonContext.Default.QueryDefinition);

        generated.Should().Be(JsonSerializer.Serialize(model));
        using var document = JsonDocument.Parse(generated);
        var fields = document.RootElement.GetProperty("fields");
        fields.EnumerateObject().Should().HaveCount(2);
        fields.GetProperty("first").GetProperty("fields").GetProperty("id").GetProperty("name").GetString().Should().Be("id");
        fields.GetProperty("First").GetProperty("fields").GetProperty("title").GetProperty("name").GetString().Should().Be("title");
    }

    [Fact]
    public void ExternalSourceGenerator_PreservesPopulatedAndEmptyCollections()
    {
        var model = QueryBuilder.CreateDefaultBuilder("Q")
            .AddFragment("Details", "User", f => f.AddField("id"))
            .AddField("user", new Dictionary<string, object?> { ["id"] = 7 },
                user => user.Directive("cached").SpreadFragment("Details")
                    .OnType("Admin", a => a.AddField("role").Directive("cached")))
            .WithMetadata(new Dictionary<string, object> { ["source"] = "client" })
            .Definition;

        var generated = JsonSerializer.Serialize(model, ConsumerJsonContext.Default.QueryDefinition);

        generated.Should().Be(JsonSerializer.Serialize(model));
        using var document = JsonDocument.Parse(generated);
        var root = document.RootElement;
        var user = root.GetProperty("fields").GetProperty("user");
        user.GetProperty("arguments").GetProperty("id").GetInt32().Should().Be(7);
        user.GetProperty("directives")[0].GetProperty("name").GetString().Should().Be("cached");
        user.GetProperty("spreadFragments")[0].GetString().Should().Be("Details");
        user.GetProperty("inlineFragments").GetProperty("Admin").GetProperty("fields")
            .GetProperty("role").GetProperty("fields").GetRawText().Should().Be("{}");
        root.GetProperty("metadata").GetProperty("source").GetString().Should().Be("client");
        root.GetProperty("namedFragments").GetProperty("Details").GetProperty("fields")
            .GetProperty("id").GetProperty("directives").GetRawText().Should().Be("[]");
    }
}
