using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class MergeVariablePruningTests
{
    private static Dictionary<string, object?> Args(string variable)
        => new() { ["id"] = new Variable(variable, "Int") };

    private static QueryBuilder Source(string name, string shape, string variable, MergingStrategy strategy)
    {
        var builder = QueryBuilder.CreateDefaultBuilder(name, strategy);
        Action<FieldBuilder> pet = fragment => fragment.AddField("pet", Args(variable));
        return shape switch
        {
            "field" => builder.AddField("user", Args(variable)),
            "inline" => builder.AddField("user", u => u.OnType("Admin", pet)),
            "nested" => builder.AddField("user", u => u.AddField("profile", p => p.OnType("Admin", pet))),
            _ => builder.AddFragment("F", "User", pet).AddField("user", u => u.SpreadFragment("F")),
        };
    }

    [Theory]
    [InlineData("field", MergingStrategy.MergeByDefault)]
    [InlineData("inline", MergingStrategy.MergeByDefault)]
    [InlineData("inline", MergingStrategy.MergeByFieldPath)]
    [InlineData("nested", MergingStrategy.MergeByFieldPath)]
    [InlineData("named", MergingStrategy.MergeByFieldPath)]
    public void Include_WhenArgumentIsOverwritten_DropsTheUnusedVariable(string shape, MergingStrategy strategy)
    {
        var target = QueryBuilder.CreateDefaultBuilder("Q", strategy)
            .Include(Source("First", shape, "$a", strategy));

        target.Include(Source("Second", shape, "$b", strategy));

        target.Definition.Variables.Select(v => v.Name).Should().Equal("$b");
    }

    [Theory]
    [InlineData(MergingStrategy.MergeByFieldPath)]
    [InlineData(MergingStrategy.NeverMerge)]
    public void Include_WhenArgumentsDiffer_KeepsBothSelectionsAndVariables(MergingStrategy strategy)
    {
        var target = QueryBuilder.CreateDefaultBuilder("Q", strategy)
            .Include(Source("First", "field", "$a", strategy))
            .Include(Source("Second", "field", "$b", strategy));

        target.Definition.Variables.Select(v => v.Name).Should().Equal("$a", "$b");
    }

    [Fact]
    public void Include_WhenSourceHasNoFields_KeepsDeclaredVariables()
    {
        var target = QueryBuilder.CreateDefaultBuilder("Q", MergingStrategy.MergeByFieldPath)
            .Include(Source("First", "field", "$a", MergingStrategy.MergeByFieldPath));

        target.Include(QueryBuilder.CreateDefaultBuilder("Empty", MergingStrategy.MergeByFieldPath));

        target.Definition.Variables.Select(v => v.Name).Should().Equal("$a");
    }
}
