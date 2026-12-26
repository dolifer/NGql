using System;
using FluentAssertions;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Extensions.PreserveAtPathTests;

public class PreserveAtPathDeduplicationTests
{
    private const string Node = "edges.node";

    private static QueryBuilder CreateSource() => QueryBuilder.CreateDefaultBuilder("Q")
        .AddField("users.edges.node.playerId")
        .AddField("users.edges.node.profile.name")
        .AddField("users.edges.node.profile.secret");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterleavedDuplicates_EqualStringsAvoidPerRequestAllocations(bool scoped)
    {
        var builder = PreservationBuilder.Create(CreateSource());
        // Create equal but distinct strings outside the measurement.
        var requests = new (string Id, string Name, string Node, string Root)[256];
        for (var i = 0; i < requests.Length; i++)
            requests[i] = (new string("playerId".AsSpan()), new string("profile.name".AsSpan()),
                new string(Node.AsSpan()), new string("users".AsSpan()));

        Repeat();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Repeat();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // Even a single new string per request would cost more than 12 KB.
        bytes.Should().BeLessThan(1024);
        builder.Build().ToString().Should().Contain("playerId").And.Contain("name").And.NotContain("secret");

        void Repeat()
        {
            foreach (var (id, name, node, root) in requests)
            {
                if (scoped)
                    builder.PreserveAtPathInRoot(id, node, root).PreserveAtPathInRoot(name, node, root);
                else
                    builder.PreserveAtPath(id, node).PreserveAtPath(name, node);
            }
        }
    }

    [Fact]
    public void RepeatingParentAndChild_ReappliesPruningInRequestOrder()
    {
        var builder = PreservationBuilder.Create(CreateSource())
            .PreserveAtPath("profile", Node)
            .PreserveAtPath("profile.name", Node);

        builder.PreserveAtPath("profile", Node).Build().ToString()
            .Should().Contain("name").And.Contain("secret").And.NotContain("playerId");
        builder.PreserveAtPath("profile.name", Node).Build().ToString()
            .Should().Contain("name").And.NotContain("secret");
    }

    [Fact]
    public void ScopedRepeat_PrunesOnlyTheSelectedRootAfterExplicitPreserve()
    {
        var source = CreateSource()
            .AddField("teams.edges.node.profile.name")
            .AddField("teams.edges.node.profile.contact");
        var builder = PreservationBuilder.Create(source)
            .PreserveAtPathInRoot("profile.name", Node, "users");

        builder.PreserveAtPath("profile.name", Node).Build().ToString()
            .Should().Contain("users").And.Contain("teams").And.NotContain("contact");
        builder.Preserve("users.edges.node.profile", "teams.edges.node.profile")
            .PreserveAtPathInRoot("profile.name", Node, "users").Build().ToString()
            .Should().Contain("users").And.Contain("name").And.NotContain("secret")
            .And.Contain("teams").And.Contain("contact");
        builder.PreserveAtPath("profile.name", Node).Build().ToString()
            .Should().Contain("teams").And.NotContain("contact").And.NotContain("secret");
    }

    [Fact]
    public void SameField_DistinguishesNodePathsAndBuilders()
    {
        var source = CreateSource()
            .AddField("users.other.playerId")
            .AddField("users.other.secret");
        var both = PreservationBuilder.Create(source)
            .PreserveAtPath("playerId", Node)
            .PreserveAtPath("playerId", "other")
            .PreserveAtPath("playerId", Node);
        var one = PreservationBuilder.Create(source).PreserveAtPath("playerId", Node);

        both.Build().ToString().Should().Contain("edges").And.Contain("other").And.NotContain("secret");
        one.Build().ToString().Should().Contain("playerId").And.NotContain("other").And.NotContain("secret");
    }

    [Fact]
    public void ScopedRequests_MatchQueryAliasIgnoringCase()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("me:viewer.node.id")
            .AddField("other.node.id");

        var result = PreservationBuilder.Create(source)
            .PreserveAtPathInRoot("id", "node", "ME")
            .PreserveAtPathInRoot("id", "node", "ME")
            .Build();

        result.ToString().Should().Contain("me:viewer").And.Contain("id").And.NotContain("other");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HitThenWithAlias_ResolvesNewResponseKeyBeforeUnderlyingName(bool useSecondBuilder)
    {
        FieldBuilder? retained = null;
        var source = QueryBuilder.CreateDefaultBuilder("Q").AddField("viewer", viewer => viewer
            .AddField("node", node => node
                .AddField("first:friend", friend => friend.AddField("name"))
                .AddField("colleague", colleague => retained = colleague.AddField("name"))
                .AddField("secret")));
        var query = useSecondBuilder ? QueryBuilder.CreateFromDefinition(source.Definition) : source;
        var builder = PreservationBuilder.Create(query).PreserveAtPath("friend.name", "node");
        builder.Build().ToString().Should().Contain("first:friend").And.NotContain("colleague");

        retained!.WithAlias("friend");

        builder.PreserveAtPath("friend.name", "node").Build().ToString()
            .Should().Contain("first:friend").And.Contain("friend:colleague").And.NotContain("secret");
    }

    [Fact]
    public void ScopedRequests_DistinguishMutationAliasesByCase()
    {
        var source = QueryBuilder.CreateMutationBuilder("M")
            .AddField("a:save.node.id")
            .AddField("A:save.node.id")
            .AddField("ignore.node.id");
        var result = PreservationBuilder.Create(source)
            .PreserveAtPathInRoot("id", "node", "a")
            .PreserveAtPathInRoot("id", "node", "A")
            .PreserveAtPathInRoot("id", "node", "a")
            .Build();

        result.ToString().Should().Contain("a:save").And.Contain("A:save").And.NotContain("ignore");
    }

    [Fact]
    public void MissThenAddField_RechecksTheSameRequest()
    {
        var source = CreateSource();
        var builder = PreservationBuilder.Create(source)
            .PreserveAtPath("playerId", Node)
            .PreserveAtPath("score", Node);

        source.AddField("users.edges.node.score");

        builder.PreserveAtPath("score", Node).Build().ToString()
            .Should().Contain("playerId").And.Contain("score").And.NotContain("secret");
    }

    [Fact]
    public void HitThenInclude_AlsoSelectsTheNewRoot()
    {
        var source = CreateSource();
        var builder = PreservationBuilder.Create(source).PreserveAtPath("playerId", Node);

        source.Include(QueryBuilder.CreateDefaultBuilder("More").AddField("teams.edges.node.playerId"));

        builder.PreserveAtPath("playerId", Node).Build().ToString()
            .Should().Contain("users").And.Contain("teams").And.NotContain("secret");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissThenEditSharedDefinition_RechecksTheSameRequest(bool editNodeDirectly)
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q").AddField("root.node.old");
        var builder = PreservationBuilder.Create(source).PreserveAtPath("id", "node");

        if (editNodeDirectly)
            FieldBuilder.Create(source.Definition.Fields["root"].Fields["node"]).AddField("id");
        else
            QueryBuilder.CreateFromDefinition(source.Definition).AddField("root.node.id");

        builder.PreserveAtPath("id", "node").Build().ToString()
            .Should().Be(QueryBuilder.CreateDefaultBuilder("Q").AddField("root.node.id").ToString());
    }

    [Fact]
    public void GetPathTo_MissThenAddNestedNodeThroughSecondBuilder_RefreshesPreservationPath()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q").AddField("root.old");
        source.GetPathTo("root", "node").Should().Equal("root");
        var builder = PreservationBuilder.Create(source).PreserveAtPath("id", "node");

        QueryBuilder.CreateFromDefinition(source.Definition).AddField("root.edges.node.id");

        source.GetPathTo("root", "node").Should().Equal("root", "edges");
        builder.PreserveAtPath("id", "node").Build().ToString()
            .Should().Be(QueryBuilder.CreateDefaultBuilder("Q").AddField("root.edges.node.id").ToString());
    }

    [Fact]
    public void HitThenAddRootThroughSecondBuilder_AlsoSelectsTheNewRoot()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q").AddField("root.node.id").AddField("root.node.old");
        var builder = PreservationBuilder.Create(source).PreserveAtPath("id", "node");

        QueryBuilder.CreateFromDefinition(source.Definition).AddField("other.node.id");

        builder.PreserveAtPath("id", "node").Build().ToString()
            .Should().Be(QueryBuilder.CreateDefaultBuilder("Q").AddField("root.node.id").AddField("other.node.id").ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HitThenRetainedBuilderEdit_RechecksPreviouslyUnmatchedRoot(bool useDefinition)
    {
        FieldBuilder? retained = null;
        var source = CreateSource().AddField("teams", teams => teams
            .AddField("edges", edges => edges
                .AddField("node", node => retained = node.AddField("other"))));
        var builder = PreservationBuilder.Create(source).PreserveAtPath("playerId", Node);
        builder.Build().ToString().Should().NotContain("teams");

        if (useDefinition)
            retained!.AddField(new FieldDefinition("playerId"));
        else
            retained!.AddField("playerId");

        builder.PreserveAtPath("playerId", Node).Build().ToString()
            .Should().Contain("users").And.Contain("teams").And.NotContain("other").And.NotContain("secret");
    }
}
