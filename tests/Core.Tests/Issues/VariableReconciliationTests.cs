using System;
using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class VariableReconciliationTests
{
    private static Dictionary<string, object?> Id(object value) => new() { ["id"] = value };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArgumentOverwrite_RemovesNestedDeclaration(bool dotted)
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q");
        var id = new Variable("$id", "ID!");
        if (dotted) query.AddField("viewer.item", Id(id)).AddField("viewer.item", Id(42));
        else query.AddField("viewer", v => v.AddField("item", Id(id)).AddField("item", Id(42)));

        query.ToString().Should().Contain("item(id:42)").And.NotContain("$id");
    }

    [Fact]
    public void Include_PrunesReplacedArgumentsAndConditions()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", f => f.Where("id", new Variable("$id", "ID!")).IncludeIf(new Variable("$old", "Boolean!")));
        query.Include(QueryBuilder.CreateDefaultBuilder("Part")
            .AddField("user", f => f.Where("id", 42).IncludeIf(new Variable("$new", "Boolean!"))));

        query.ToString().Should().StartWith("query Q($new:Boolean!){")
            .And.Contain("user(id:42) @include(if:$new)");
    }

    [Theory]
    [InlineData("$id", "ID!")]
    [InlineData("$ID", "ID")]
    public void ArgumentReplacement_DeclaresOnlyFinalNameAndType(string name, string type)
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("user", f =>
            f.Where("id", new Variable("$id", "ID")).Where("id", new Variable(name, type)));

        query.ToString().Should().StartWith($"query Q({name}:{type}){{").And.Contain($"user(id:{name})");
    }

    [Fact]
    public void ConditionalReplacement_UsesNewTypeEvenWithBareReference()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("x", f => f.IncludeIf(new Variable("$a", "Boolean!")).IncludeIf(new Variable("$a", "Boolean")))
            .AddField("y", f => f.SkipIf("$a"));

        query.ToString().Should().StartWith("query Q($a:Boolean){");
    }

    [Fact]
    public void DifferentCase_NamesAreIndependent()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("a", Id(new Variable("$id", "ID")))
            .AddField("b", Id(new Variable("$ID", "ID")));

        query.ToString().Should().Contain("$id:ID").And.Contain("$ID:ID");
        query.AddField("a", Id(1));
        query.ToString().Should().StartWith("query Q($ID:ID){");
    }

    [Fact]
    public void LiveConflictingTypes_AreRejectedInsteadOfRenderingDuplicateDeclarations()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("a", Id(new Variable("$id", "ID")))
            .AddField("b", Id(new Variable("$id", "Int")));
        var render = () => query.ToString();
        render.Should().Throw<InvalidOperationException>().WithMessage("*$id*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedAlias_DoesNotLeakArgumentOrConditionVariables(bool callback)
    {
        var query = QueryBuilder.CreateMutationBuilder("M").AddField("first:save.id");
        var before = query.ToString();
        var arguments = Id(new Variable("$id", "ID!"));

        Action add = () =>
        {
            if (callback)
                query.AddField("publish", arguments, f => f.WithAlias("first").IncludeIf(new Variable("$flag", "Boolean!")));
            else
                query.AddField("first:publish", arguments);
        };

        add.Should().Throw<InvalidOperationException>();
        query.ToString().Should().Be(before);
    }

    [Fact]
    public void FailedNestedCallback_KeepsEarlierLiveAndExplicitVariables()
    {
        FieldBuilder? retained = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", f => retained = f.Where("id", new Variable("$id", "ID!")));
        query.Definition.Variables.Add(new Variable("$manual", "Int"));
        var before = query.ToString();

        var add = () => retained!.AddField("child", c =>
        {
            c.Where("id", new Variable("$leaked", "ID!"));
            throw new NotSupportedException();
        });

        add.Should().Throw<NotSupportedException>();
        query.ToString().Should().Be(before);
    }

    [Fact]
    public void Preserve_BareConditionUsesOriginalDeclarationWithOrWithoutItsTypedUse()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("x", f => f.IncludeIf(new Variable("$a", "Boolean")))
            .AddField("y", f => f.SkipIf("$a"));

        PreservationBuilder.Create(query).Preserve("x", "y").Build().ToString().Should().Be(query.ToString());
        PreservationBuilder.Create(query).Preserve("y").Build().ToString()
            .Should().StartWith("query Q($a:Boolean){").And.Contain("y @skip(if:$a)");
    }

    [Fact]
    public void ConditionalReplacement_DistinguishesCaseOnlyChanges()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("x", f => f.IncludeIf(new Variable("$a", "Boolean!")).IncludeIf(new Variable("$A", "Boolean!")));

        query.ToString().Should().StartWith("query Q($A:Boolean!){").And.Contain("x @include(if:$A)");
    }

    [Fact]
    public void TypeReplacement_ReentrantReadDoesNotCommitOrRejectPendingDeclarations()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("user", Id(new Variable("$id", "ID")));
        query.AddField("user", f =>
        {
            f.Where("id", new Variable("$id", "ID!"));
            _ = query.ToString();
        });

        query.ToString().Should().StartWith("query Q($id:ID!){");
    }

    [Fact]
    public void FailedFragmentCallback_DoesNotLeakPendingDirective()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("viewer");
        var add = () => query.AddFragment("Details", "User", f =>
        {
            f.IncludeIf(new Variable("$leaked", "Boolean!"));
            throw new NotSupportedException();
        });

        add.Should().Throw<NotSupportedException>();
        query.Definition.Variables.Should().BeEmpty();
    }

    [Fact]
    public void Preserve_BareConditionDoesNotBorrowTypeFromDifferentCase()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("x", f => f.IncludeIf(new Variable("$a", "Boolean")))
            .AddField("y", f => f.SkipIf("$A"));

        PreservationBuilder.Create(query).Preserve("y").Build().ToString()
            .Should().StartWith("query Q($A:Boolean!){").And.Contain("y @skip(if:$A)");
    }

    [Fact]
    public void MergeByFieldPath_KeepsArgumentsWithCaseDistinctVariablesSeparate()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q", MergingStrategy.MergeByFieldPath)
            .Include(QueryBuilder.CreateDefaultBuilder("A").AddField("user", Id(new Variable("$id", "ID"))))
            .Include(QueryBuilder.CreateDefaultBuilder("B").AddField("user", Id(new Variable("$ID", "ID"))));

        query.Definition.Fields.Should().HaveCount(2);
        query.ToString().Should().Contain("user(id:$id)").And.Contain("user(id:$ID)");
    }
}
