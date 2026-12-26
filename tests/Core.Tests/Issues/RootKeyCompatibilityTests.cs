using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class RootKeyCompatibilityTests
{
    private static Dictionary<string, object?> Id(object value) => new() { ["id"] = value };

    [Theory]
    [InlineData("publish:archive", "publish")]
    [InlineData("publish", "publish:archive")]
    [InlineData("publish:archive", "publish:delete")]
    [InlineData("publish:archive", "publish:Archive")]
    public void MutationConflict_RejectsAllInsertionPathsWithoutChangingTheWrite(string original, string conflict)
    {
        var mutation = QueryBuilder.CreateMutationBuilder("M").AddField(original, Id(1), new[] { "id" });
        var before = mutation.ToString();
        var nextId = new Variable("$next", "ID!");
        var incoming = QueryBuilder.CreateMutationBuilder("Part")
            .AddField("other", Id(nextId))
            .AddField(conflict, Id(2), new[] { "status" });

        Action[] additions =
        [
            () => mutation.AddField(conflict),
            () => mutation.AddField(conflict, Id(nextId)),
            () => mutation.AddField(conflict + ".status"),
            () => mutation.AddField(conflict + ".details", f => f.AddField("status")),
            () => mutation.AddField(conflict, f => f.Where("id", nextId).AddField("status")),
            () => mutation.Include(incoming)
        ];
        foreach (var add in additions)
        {
            add.Should().Throw<InvalidOperationException>().WithMessage("Response key 'publish' already belongs to '*'.");
            mutation.ToString().Should().Be(before);
            mutation.Definition.Variables.Should().BeEmpty();
        }
    }

    [Fact]
    public void MutationFields_ExposeLegacyNamesAndExactResponseKeysAsTheBuilderChanges()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("M").AddField("a:archive.id");
        var fields = mutation.Definition.Fields;
        fields.Keys.Should().Equal("archive");
        fields.Single().Key.Should().Be("archive");
        ((System.Collections.IEnumerable)fields).GetEnumerator().MoveNext().Should().BeTrue();
        fields.ContainsKey("ARCHIVE").Should().BeTrue();
        fields.TryGetValue("Archive", out var first).Should().BeTrue();
        fields["a"].Should().BeSameAs(first);
        fields.ContainsKey("A").Should().BeFalse();

        mutation.AddField("A:archive.status");
        fields.Keys.Should().Equal("a", "A");
        fields["archive"].Should().BeSameAs(first);
        fields["A"].Should().NotBeSameAs(first);
        mutation.AddField("archive:publish.ok");
        fields["archive"].Name.Should().Be("publish");
        fields.Keys.Should().Equal("a", "A", "publish");
    }

    [Fact]
    public void QueryConflict_RejectsAnAliasStoredUnderTheFirstFieldName()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("same:user.id");
        var before = query.ToString();
        var conflicting = QueryBuilder.CreateDefaultBuilder("Other").AddField("same:account.name");

        query.Invoking(q => q.AddField("same:account.name")).Should().Throw<InvalidOperationException>();
        query.Invoking(q => q.AddField("account", f => f.WithAlias("same"))).Should().Throw<InvalidOperationException>();
        query.Invoking(q => q.Include(conflicting)).Should().Throw<InvalidOperationException>();
        query.ToString().Should().Be(before);
    }

    [Theory]
    [InlineData(MergingStrategy.MergeByDefault)]
    [InlineData(MergingStrategy.MergeByFieldPath)]
    [InlineData(MergingStrategy.NeverMerge)]
    public void CaseDistinctAliases_SurviveIncludeAndPreserve(MergingStrategy strategy)
    {
        var source = QueryBuilder.CreateDefaultBuilder("Source")
            .AddField("a:user", Id(1), new[] { "id" })
            .AddField("b:user", Id(2), new[] { "name" })
            .AddField("B:user", Id(3), new[] { "title" });
        var query = QueryBuilder.CreateDefaultBuilder("Q", strategy).Include(source);
        query.ToString().Should().Contain("a:user(id:1)").And.Contain("b:user(id:2)").And.Contain("B:user(id:3)");

        var preserved = PreservationBuilder.Create(query).Preserve("B.title").Build();
        preserved.Definition.Fields.Should().ContainSingle().Which.Value.Alias.Should().Be("B");
        preserved.ToString().Should().Contain("B:user(id:3)").And.Contain("title");
        PreservationBuilder.Create(query).Preserve("b", "B").Build().Definition.Fields.Should().HaveCount(2);
    }

    [Fact]
    public void CaseDistinctCallbackAliases_ResolveToTheirOwnPaths()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("a:user.id")
            .AddField("user", f => f.WithAlias("b").AddField("posts.title"))
            .AddField("user", f => f.WithAlias("B").AddField("reviews.title"));

        query.GetPathTo("b", "title").Should().Equal("b", "posts");
        query.GetPathTo("B", "title").Should().Equal("B", "reviews");
        PreservationBuilder.Create(query).PreserveAtPathInRoot("title", "reviews", "B")
            .Build().ToString().Should().Contain("B:user").And.NotContain("b:user");
    }

    [Fact]
    public void CaseDistinctQueryAliases_KeepUnrelatedNamesCaseInsensitive()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("account.id")
            .AddField("a:user.name")
            .AddField("b:user.id");
        var captured = query.Definition.Fields;
        query.AddField("User B:user.title")
            .AddField("Profile A:user.username")
            .AddField("ACCOUNT.email");

        captured.Should().HaveCount(5);
        captured["B"].Fields.Should().ContainKey("title");
        query.Definition.Fields["Account"].Fields.Keys.Should().BeEquivalentTo("id", "email");
        PreservationBuilder.Create(query).Preserve("a", "A", "b", "B").Build().Definition.Fields.Should().HaveCount(4);
    }

    [Fact]
    public void PreserveAtPathInRoot_AliasMatchingOperationName_UsesTheSelectedField()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("first", f => f.AddField("posts.id"))
            .AddField("Q:user.reviews.title");

        query.GetPathTo("Q", "reviews").Should().Equal("first");
        var preserved = PreservationBuilder.Create(query).PreserveAtPathInRoot("title", "reviews", "Q").Build();
        preserved.ToString().Should().Contain("Q:user").And.Contain("title").And.NotContain("first");
    }

    [Fact]
    public void SecondaryAlias_RejectsOccupiedStorageBeforeMerging()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("u:user.id").AddField("a:account.title");
        var before = query.ToString();
        var part = QueryBuilder.CreateDefaultBuilder("Part").AddField("user:account.name");
        query.Invoking(q => q.Include(part)).Should().Throw<InvalidOperationException>();
        query.Invoking(q => q.AddField("user:account.name")).Should().Throw<InvalidOperationException>();
        query.ToString().Should().Be(before);
    }

    [Fact]
    public void FirstAlias_CaseDistinctSiblingSurvivesPreservation()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("a:user.name").AddField("A:user.title");
        PreservationBuilder.Create(query).Preserve("a", "A").Build().Definition.Fields.Should().HaveCount(2);
    }

    [Fact]
    public void MultipleCaseCollisions_KeepAllAliasesAddressable()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("first:user.name")
            .AddField("b:user.id").AddField("B:user.title")
            .AddField("c:user.email").AddField("C:user.phone")
            .AddField("b:user.handle").AddField("C:user.secret");
        var fields = query.Definition.Fields;
        fields.Should().HaveCount(5);
        fields["b"].Fields.Keys.Should().BeEquivalentTo("id", "handle");
        fields["C"].Fields.Keys.Should().BeEquivalentTo("phone", "secret");
#if NET9_0_OR_GREATER
        // Exercise the same alternate lookup used for span-based path insertions.
        var comparer = (IAlternateEqualityComparer<ReadOnlySpan<char>, string>)query.Definition.FieldsInternal.Comparer;
        comparer.Create("field").Should().Be("field");
#endif
    }
}
