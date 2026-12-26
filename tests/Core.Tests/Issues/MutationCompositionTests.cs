using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class MutationCompositionTests
{
    private static QueryBuilder Archive(string name, string root, int id) =>
        QueryBuilder.CreateMutationBuilder(name)
            .AddField(root, new Dictionary<string, object?> { ["id"] = id }, new[] { "post.id" });

    [Theory]
    [InlineData(MergingStrategy.MergeByDefault)]
    [InlineData(MergingStrategy.MergeByFieldPath)]
    [InlineData(MergingStrategy.NeverMerge)]
    public void Include_KeepsResponseKeysAndArgumentsInSourceOrder(MergingStrategy strategy)
    {
        var result = QueryBuilder.CreateMutationBuilder("Workflow", strategy)
            .Include(Archive("First", "first:archive", 10))
            .Include(Archive("Bare", "archive", 20))
            .Include(Archive("Second", "First:archive", 30));

        result.GetPathTo("First", "id").Should().Equal("first", "post");
        result.GetPathTo("Bare", "id").Should().Equal("archive", "post");
        result.GetPathTo("Second", "id").Should().Equal("First", "post");
        result.ToString().Should().Be("""
            mutation Workflow{
                first:archive(id:10){
                    post{
                        id
                    }
                }
                archive(id:20){
                    post{
                        id
                    }
                }
                First:archive(id:30){
                    post{
                        id
                    }
                }
            }
            """);
    }

    [Theory]
    [InlineData(MergingStrategy.MergeByDefault)]
    [InlineData(MergingStrategy.MergeByFieldPath)]
    public void Include_IdenticalArguments_MergesOnlyMatchingResponseKey(MergingStrategy strategy)
    {
        var result = QueryBuilder.CreateMutationBuilder("Workflow", strategy)
            .Include(Archive("Bare", "archive", 42))
            .Include(Archive("Alias", "one:archive", 42))
            .Include(Archive("Second", "two:archive", 42))
            .Include(QueryBuilder.CreateMutationBuilder("More")
                .AddField("one:archive", new Dictionary<string, object?> { ["id"] = 42 }, new[] { "status" }));

        result.Definition.Fields.Keys.Should().Equal("archive", "one", "two");
        result.Definition.Fields["one"].Fields.Keys.Should().BeEquivalentTo("post", "status");
        result.Definition.Fields["archive"].Fields.Keys.Should().Equal("post");
        result.Definition.Fields["two"].Fields.Keys.Should().Equal("post");
        result.GetPathTo("More").Should().Equal("one");
    }

    [Fact]
    public void Include_QueryFragment_MapsSourceToMutationResponseKey()
    {
        var result = QueryBuilder.CreateMutationBuilder("Workflow")
            .Include(QueryBuilder.CreateDefaultBuilder("Part").AddField("a:archive.post.id"));

        result.Definition.Fields.Keys.Should().Equal("archive");
        result.Definition.Fields["a"].Alias.Should().Be("a");
        result.GetPathTo("Part").Should().Equal("a");
        result.GetPathTo("Part", "id").Should().Equal("a", "post");
    }

    [Fact]
    public void Preserve_PrefersExactRootKeysIncludingBareField()
    {
        var source = QueryBuilder.CreateMutationBuilder("Workflow")
            .AddField("first:archive", new Dictionary<string, object?> { ["id"] = 1 }, new[] { "id" })
            .AddField("archive", new Dictionary<string, object?> { ["id"] = 2 }, new[] { "id" })
            .AddField("First:archive", new Dictionary<string, object?> { ["id"] = 3 }, new[] { "id" });

        var result = PreservationBuilder.Create(source)
            .Preserve("First.id", "archive.id", "first.id").Build();

        result.Definition.Fields.Keys.Should().Equal("first", "archive", "First");
        result.ToString().Should().Be(source.ToString());
    }

    [Fact]
    public void PreserveAtPathInRoot_ChoosesExactAliasBeforeCaseInsensitiveMatch()
    {
        var source = QueryBuilder.CreateMutationBuilder("Workflow")
            .AddField("first:archive.post.title")
            .AddField("First:archive.post.id")
            .AddField("First:archive.post.secret");

        var result = PreservationBuilder.Create(source).PreserveAtPathInRoot("id", "post", "First").Build();

        result.Definition.Fields.Keys.Should().Equal("archive");
        result.Definition.Fields["First"].Alias.Should().Be("First");
        result.ToString().Should().Contain("id").And.NotContain("secret");
    }

    [Fact]
    public void Include_MergeByFieldPath_SuffixesConflictsPerCaseSensitiveKey()
    {
        var result = QueryBuilder.CreateMutationBuilder("Workflow", MergingStrategy.MergeByFieldPath)
            .Include(Archive("A", "one:archive", 10))
            .Include(Archive("B", "One:archive", 10))
            .Include(Archive("C", "one:archive", 20))
            .Include(Archive("D", "One:archive", 20));

        result.Definition.Fields.Keys.Should().Equal("one", "One", "one_1", "One_1");
        result.GetPathTo("C", "id").Should().Equal("one_1", "post");
        result.GetPathTo("D", "id").Should().Equal("One_1", "post");
    }

    [Fact]
    public void Preserve_MissingAliasAndAmbiguousName_DoNotSelectAnotherWrite()
    {
        var source = QueryBuilder.CreateMutationBuilder("Workflow")
            .AddField("a:archive.post.id")
            .AddField("b:archive.post.id")
            .AddField("keep.post.id");

        var result = PreservationBuilder.Create(source).Preserve("keep", "A", "archive")
            .PreserveAtPathInRoot("id", "post", "B").Build();

        result.Definition.Fields.Keys.Should().Equal("keep");
        source.GetPathTo("A", "id").Should().Equal("A");
        source.GetPathTo("archive", "id").Should().Equal("archive");
    }

    [Fact]
    public void Preserve_UniqueFieldName_ResolvesTheAlias()
    {
        var source = Archive("Workflow", "save:archive", 7);
        var result = PreservationBuilder.Create(source).Preserve("archive.post.id").Build();

        result.ToString().Should().Be(source.ToString());
        source.GetPathTo("archive", "id").Should().Equal("save", "post");
    }
}
