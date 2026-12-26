using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class StandaloneFieldBuilderTests
{
    [Fact]
    public void AliasAndTypeEdits_DoNotMutateOriginalOrPreviouslyBuiltRecords()
    {
        var original = new FieldDefinition("user");
        var builder = FieldBuilder.Create(original);
        var set = new HashSet<FieldDefinition> { original };

        var aliased = builder.WithAlias("me").Build();
        aliased.IsArray.Should().BeFalse();
        var typed = builder.WithType("User[]").Build();

        set.Contains(original).Should().BeTrue();
        original.Alias.Should().BeNull();
        aliased.Alias.Should().Be("me");
        aliased.Type.Should().Be("String");
        typed.Alias.Should().Be("me");
        typed.Type.Should().Be("User[]");
        typed.IsArray.Should().BeTrue();
    }

    [Fact]
    public void DictionaryFactory_PreservesOriginalDottedField()
    {
        var fields = new Dictionary<string, FieldDefinition>();
        var builder = FieldBuilder.Create(fields, "user.name");
        var original = builder.Build();

        var copy = builder.WithType("Name").WithAlias("label").Build();

        fields["user"].Fields["name"].Should().BeSameAs(original);
        original.Type.Should().Be("String");
        original.Alias.Should().BeNull();
        copy.Type.Should().Be("Name");
        copy.Alias.Should().Be("label");
    }

    [Fact]
    public void RewrappingMutationRoot_DoesNotRenameOriginalWrite()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("M").AddField("del.id");

        var copy = FieldBuilder.Create(mutation.Definition.Fields["del"]).WithAlias("renamed").Build();

        copy.Alias.Should().Be("renamed");
        mutation.Definition.Fields["del"].Alias.Should().BeNull();
        mutation.ToString().Should().Contain("del{").And.NotContain("renamed");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankAlias_PreservesStandaloneValueAndClearsAttachedAlias(string? alias)
    {
        var standalone = FieldBuilder.Create(new FieldDefinition("save")).WithAlias(alias!).Build();
        standalone.Alias.Should().Be(alias);

        FieldBuilder? retained = null;
        var mutation = QueryBuilder.CreateMutationBuilder("M")
            .AddField("save", f => retained = f.WithAlias("first").AddField("id"))
            .AddField("send", f => f.WithAlias("second").WithAlias(alias!).AddField("id"));

        retained!.WithAlias(alias!);

        mutation.Definition.Fields.Keys.Should().Equal("save", "send");
        mutation.Definition.Fields["save"].Alias.Should().BeNull();
        mutation.Definition.Fields["send"].Alias.Should().BeNull();
        mutation.ToString().Should().NotContain(":");
    }
}
