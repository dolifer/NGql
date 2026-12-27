using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

/// <summary>
/// Fragment maps and spreads created after a fluent builder call must survive the callback.
/// Earlier implementations copied the field and discarded collections added to the copy.
/// </summary>
public class FragmentSurfaceStaleCopyTests
{
    [Fact]
    public void AddFragment_SpreadAfterWithAlias_KeepsSpread()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddFragment("Audit", "User", f => f.AddField("updatedAt"))
            .AddFragment("Card", "User", f => f
                .AddField("id")
                .WithAlias("x")
                .SpreadFragment("Audit"))
            .AddField("users", u => u.SpreadFragment("Card"));

        // Assert
        query.ToString().Should().Contain("...Audit",
            "spreads recorded after WithAlias must reach the fragment");
    }

    [Fact]
    public void OnType_SpreadAfterWhere_KeepsSpread()
    {
        // Where now initializes arguments in place. A subsequent spread must still survive.
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddFragment("Card", "User", f => f.AddField("id"))
            .AddField("nodes", n => n.OnType("User", r => r
                .Where("first", 10)
                .SpreadFragment("Card")));

        // Assert
        query.ToString().Should().Contain("...Card",
            "spreads recorded after Where must reach the inline fragment");
    }

    [Fact]
    public void AddFragment_NestedOnTypeAfterWithType_KeepsNestedFragment()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddFragment("Card", "Node", f => f
                .AddField("id")
                .WithType("Node")
                .OnType("User", u => u.AddField("email")))
            .AddField("nodes", n => n.SpreadFragment("Card"));

        // Assert
        query.ToString().Should().Contain("... on User",
            "nested fragments recorded after WithType must reach the fragment");
    }
}
