using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class ResponseKeyResolutionTests
{
    private static QueryBuilder Query() => QueryBuilder.CreateDefaultBuilder("Q");

    private static QueryBuilder TwoAliases() => Query().AddField("a:user.x").AddField("b:user.y");

    private static QueryBuilder AutoAliased()
    {
        var first = QueryBuilder.CreateDefaultBuilder("First")
            .AddField("user", new Dictionary<string, object?> { ["id"] = 1 }, new[] { "x" });
        var second = QueryBuilder.CreateDefaultBuilder("Second")
            .AddField("user", new Dictionary<string, object?> { ["id"] = 2 }, new[] { "y" });

        return QueryBuilder.CreateDefaultBuilder("Q", MergingStrategy.MergeByFieldPath)
            .Include(first)
            .Include(second);
    }

    [Theory]
    [InlineData("field")]
    [InlineData("secondaryAlias")]
    [InlineData("mutationAliases")]
    [InlineData("mutationNameThenAlias")]
    public void AddField_AliasOwnedByAnotherField_Throws(string scenario)
    {
        Action add = scenario switch
        {
            "field" => () => Query().AddField("b.z").AddField("a:user.x").AddField("b:user.y"),
            "secondaryAlias" => () => TwoAliases().AddField("b:account.z"),
            "mutationAliases" => () => QueryBuilder.CreateMutationBuilder("M").AddField("x:del.id").AddField("x:add.id"),
            _ => () => QueryBuilder.CreateMutationBuilder("M").AddField("x.id").AddField("x:add.id"),
        };

        add.Should().Throw<InvalidOperationException>().WithMessage("Response key '*' already belongs to '*'.");
    }

    [Fact]
    public void AddField_AliasOwnedByAnotherFieldWithCallback_Throws()
    {
        var add = () => TwoAliases().AddField("b:account", f => f.AddField("z"));

        add.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddField_AutoAliasedResponseKey_ExtendsThatSelection(bool callback)
    {
        var query = AutoAliased();

        if (callback) query.AddField("user_1", f => f.AddField("z"));
        else query.AddField("user_1.z");

        query.Definition.Fields.Should().HaveCount(2);
        query.Definition.Fields["user_1"].Fields.Keys.Should().BeEquivalentTo("y", "z");
    }

    [Fact]
    public void AddField_PreservedSecondaryAlias_ExtendsThatSelection()
    {
        var preserved = PreservationBuilder.Create(TwoAliases()).Preserve("b.y").Build();

        preserved.AddField("b:user.z");

        preserved.Definition.Fields.Should().ContainSingle()
            .Which.Value.Fields.Keys.Should().BeEquivalentTo("y", "z");
    }

    [Theory]
    [InlineData("user.Name", "name", null, "Name")]
    [InlineData("user.Profile.id", "profile", "x", "Profile")]
    [InlineData("user.p:posts.title", "posts", "id", "posts")]
    public void AddField_CallbackChild_ReusesExistingChild(string existing, string child, string? nested, string expected)
    {
        var query = Query().AddField(existing);

        query.AddField("user", user =>
        {
            if (nested is null) user.AddField(child);
            else user.AddField(child, c => c.AddField(nested));
        });

        query.Definition.Fields["user"].Fields.Should().ContainSingle().Which.Value.Name.Should().Be(expected);
    }

    [Fact]
    public void AddField_CallbackChildWithAlias_AdoptsAliasOnExistingChild()
    {
        var query = Query().AddField("user.posts.title");

        query.AddField("user", user => user.AddField("p:posts", posts => posts.AddField("id")));

        query.ToString().Should().Contain("p:posts").And.Contain("title").And.Contain("id");
        query.Definition.Fields["user"].Fields.Should().ContainSingle();
    }

    [Fact]
    public void AddField_AliasMatchingAReleasedName_Succeeds()
    {
        var query = Query().AddField("u:user.x").AddField("user:account.z");

        query.Definition.Fields.Values.Select(f => f.Alias).Should().BeEquivalentTo("u", "user");
    }

    [Fact]
    public void Include_MergeByFieldPath_PrefersSameResponseKey()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q", MergingStrategy.MergeByFieldPath)
            .Include(TwoAliases())
            .Include(QueryBuilder.CreateDefaultBuilder("Other").AddField("b:user.z"));

        query.Definition.Fields.Values.Single(f => f.Alias == "b").Fields.Keys.Should().BeEquivalentTo("y", "z");
    }
}
