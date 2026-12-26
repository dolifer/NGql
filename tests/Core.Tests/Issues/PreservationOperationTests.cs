using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class PreservationOperationTests
{
    [Fact]
    public void Preserve_Mutation_KeepsOperationAndSourceOrder()
    {
        var source = QueryBuilder.CreateMutationBuilder("Workflow")
            .AddField("publishPost.id")
            .AddField("publishPost.title")
            .AddField("archivePost.id")
            .AddField("deletePost.id");

        var result = PreservationBuilder.Create(source)
            .Preserve("archivePost.id", "publishPost.id").Build();

        result.ToString().Should().Be("""
            mutation Workflow{
                publishPost{
                    id
                }
                archivePost{
                    id
                }
            }
            """);
    }

    [Fact]
    public void Preserve_SingleRootMutation_KeepsOperation()
    {
        var source = QueryBuilder.CreateMutationBuilder("Create").AddField("createUser.id");

        var result = PreservationBuilder.Create(source).Preserve("createUser.id").Build();

        result.ToString().Should().Be(source.ToString());
    }

    [Fact]
    public void Preserve_Subscription_KeepsOperation()
    {
        var source = QueryBuilder.CreateSubscriptionBuilder("Events")
            .AddField("orderUpdated.id")
            .AddField("orderUpdated.total");

        var result = PreservationBuilder.Create(source).Preserve("orderUpdated.id").Build();

        result.ToString().Should().StartWith("subscription Events{")
            .And.Contain("orderUpdated").And.Contain("id").And.NotContain("total");
    }

    [Fact]
    public void Preserve_SiblingAliases_KeepsBothLeaves()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", u => u.AddField("a:id").AddField("b:id"));

        var result = PreservationBuilder.Create(source).Preserve("user.a", "user.b").Build();

        result.ToString().Should().Be(source.ToString());
    }

    [Fact]
    public void Preserve_AliasAndUnderlyingName_DoNotDuplicateTheSameSelection()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", u => u.AddField("a:id").AddField("b:id"));

        var result = PreservationBuilder.Create(source).Preserve("user.a", "user.b", "user.id").Build();

        result.ToString().Should().Be(source.ToString());
    }

    [Fact]
    public void Preserve_SiblingAliases_KeepsChildSelectionsSeparate()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", u => u
                .AddField("a:friend", f => f.AddField("name").AddField("email"))
                .AddField("b:friend", f => f.AddField("name").AddField("email")));
        var expected = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", u => u
                .AddField("a:friend", f => f.AddField("name"))
                .AddField("b:friend", f => f.AddField("email")));

        var result = PreservationBuilder.Create(source)
            .Preserve("user.a.name", "user.b.email").Build();

        result.ToString().Should().Be(expected.ToString());
    }

    [Fact]
    public void Preserve_InlineFragment_KeepsItsConditionAndFieldVariables()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("node", n => n.OnType("Admin", a => a
                .IncludeIf(new Variable("$show", "Boolean!"))
                .AddField("permissions", new Dictionary<string, object?> { ["limit"] = new Variable("$count", "Int") })))
            .AddField("extra", f => f.SkipIf(new Variable("$unused", "Boolean!")));

        var result = PreservationBuilder.Create(source).Preserve("node").Build();

        result.ToString().Should().StartWith("query Q($count:Int, $show:Boolean!){")
            .And.Contain("... on Admin @include(if:$show)").And.Contain("permissions(limit:$count)")
            .And.NotContain("$unused");
    }

    [Fact]
    public void Preserve_InlineFragmentsInsideNamedFragment_KeepsNestedVariables()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddFragment("Details", "Node", f => f.OnType("User", u => u
                .OnType("Admin", a => a.SkipIf(new Variable("$skip", "Boolean!")).AddField("permissions"))))
            .AddField("node", n => n.SpreadFragment("Details"));

        var result = PreservationBuilder.Create(source).Preserve("node").Build();

        result.ToString().Should().StartWith("query Q($skip:Boolean!){")
            .And.Contain("... on Admin @skip(if:$skip)");
    }
}
