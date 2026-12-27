using System;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class FluentAliasIncludeTests
{
    [Fact]
    public void Include_AliasesFromOneQuery_KeepArgumentsAndSelectionsSeparate()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Part")
            .AddField("user", u => u.WithAlias("one").Where("id", 1).AddField("name"))
            .AddField("user", u => u.WithAlias("two").Where("id", 2).AddField("email"));

        var target = QueryBuilder.CreateDefaultBuilder("All").Include(source);

        target.ToString().Should().Be("""
            query All{
                one:user(id:1){
                    name
                }
                two:user(id:2){
                    email
                }
            }
            """);
    }

    [Theory]
    [InlineData(MergingStrategy.MergeByDefault)]
    [InlineData(MergingStrategy.MergeByFieldPath)]
    public void Include_IdenticalArguments_MergesOnlyMatchingExplicitAliases(MergingStrategy strategy)
    {
        var source = QueryBuilder.CreateDefaultBuilder("Part")
            .AddField("one:user.name")
            .AddField("user", u => u.WithAlias("two").AddField("email"))
            .AddField("two:user.phone");
        var target = QueryBuilder.CreateDefaultBuilder("All", strategy).Include(source).Include(source);

        target.ToString().Should().Be("""
            query All{
                one:user{
                    name
                }
                two:user{
                    email
                    phone
                }
            }
            """);
        target.GetPathTo("Part", "phone").Should().Equal("two");
    }

    [Fact]
    public void Include_WithExistingAlias_MergesTheMatchingSibling()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Part")
            .AddField("one:user.name")
            .AddField("two:user.email");
        var target = QueryBuilder.CreateDefaultBuilder("All", MergingStrategy.MergeByFieldPath)
            .AddField("two:user.phone").Include(source);

        target.ToString().Should().Be("""
            query All{
                one:user{
                    name
                }
                two:user{
                    email
                    phone
                }
            }
            """);
    }

    [Fact]
    public void Include_AliasConflictsWithExistingField_RejectsWithoutOverwriting()
    {
        var target = QueryBuilder.CreateDefaultBuilder("All")
            .AddField("one:user.name")
            .AddField("viewer.id");
        var before = target.ToString();
        var source = QueryBuilder.CreateDefaultBuilder("Part")
            .AddField("user", u => u.WithAlias("viewer").AddField("email"));

        var include = () => target.Include(source);

        include.Should().Throw<InvalidOperationException>()
            .WithMessage("Response key 'viewer' already belongs to 'viewer'.");
        target.ToString().Should().Be(before);
    }
}
