using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class MutationRootAliasTests
{
    [Fact]
    public void DistinctAliases_ExecuteInInsertionOrder()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("second:archivePost")
            .AddField("first:archivePost")
            .AddField("First:archivePost");

        mutation.ToString().Should().Be("""
            mutation Archive{
                second:archivePost
                first:archivePost
                First:archivePost
            }
            """);
    }

    [Fact]
    public void BareRootAndAliasedPaths_AccumulateSelectionsIndependently()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("z:archivePost.title")
            .AddField("archivePost.status")
            .AddField("a:archivePost.name")
            .AddField("z:archivePost.id");

        mutation.ToString().Should().Be("""
            mutation Archive{
                z:archivePost{
                    id
                    title
                }
                archivePost{
                    status
                }
                a:archivePost{
                    name
                }
            }
            """);
    }

    [Fact]
    public void CapturedDottedField_UsesAliasedRootForAncestorLookup()
    {
        FieldBuilder? captured = null;
        var mutation = QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("archivePost.owner.id")
            .AddField("other:archivePost.owner", owner => captured = owner.AddField("name"));

        captured!.Where("active", true);

        captured.Build().Path.Should().Be("other.owner");
        mutation.ToString().Should().Be("""
            mutation Archive{
                archivePost{
                    owner{
                        id
                    }
                }
                other:archivePost{
                    owner(active:true){
                        name
                    }
                }
            }
            """);
    }

    [Fact]
    public void AliasedOverloads_KeepEachRootsArgumentsAndMergeMatchingSelections()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("archivePost", new Dictionary<string, object?> { ["id"] = 1 }, new[] { "status" })
            .AddField("z:archivePost", new Dictionary<string, object?> { ["id"] = 2 }, f => f.AddField("title"))
            .AddField("a:archivePost", new Dictionary<string, object?> { ["id"] = 3 }, new[] { "name" })
            .AddField("z:archivePost", new Dictionary<string, object?> { ["id"] = 2 }, new[] { "id" });

        mutation.ToString().Should().Be("""
            mutation Archive{
                archivePost(id:1){
                    status
                }
                z:archivePost(id:2){
                    id
                    title
                }
                a:archivePost(id:3){
                    name
                }
            }
            """);
    }
}
