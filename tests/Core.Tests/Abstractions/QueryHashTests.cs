using System;
using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Abstractions;

public class QueryHashTests
{
    private sealed record Tag(string Name, int Order);

    private static QueryBuilder Query(object? meta = null) => QueryBuilder
        .CreateDefaultBuilder("Q")
        .AddField("user.name")
        .WithMetadata(new Dictionary<string, object> { ["tag"] = meta! });

    private static byte[] HashOf(object? meta) => Query(meta).Definition.ComputeHash();

    public static TheoryData<object?, object?> DifferentValues => new()
    {
        { 1, "1" },
        { 1L, 2L },
        { 1.5m, 2.5m },
        { 1.5, 2.5 },
        { double.NaN, "NaN" },
        { true, "true" },
        { null, "null" },
        { new Variable("$a", "Int"), new Variable("$a", "String") },
        { new EnumValue("A"), "A" },
        { typeof(int), typeof(long) },
        { new Dictionary<string, object> { ["a"] = 1 }, new Dictionary<string, object> { ["a"] = 2 } },
        { new[] { 1, 2 }, new[] { 12 } },
        { new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2000, 1, 1, 0, 0, 0, 1, DateTimeKind.Utc) },
        { Guid.Empty, Guid.Empty.ToString() },
        { DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddTicks(1) },
        { TimeOnly.MinValue, TimeOnly.MinValue.Add(TimeSpan.FromTicks(1)) },
        { typeof(List<>).GetGenericArguments()[0], typeof(int) },
        { new Tag("a", 1), new Tag("a", 2) },
    };

    [Theory]
    [MemberData(nameof(DifferentValues))]
    public void ComputeHash_DifferentMetadataValues_Differ(object? left, object? right)
    {
        HashOf(left).Should().NotEqual(HashOf(right));
        HashOf(left).Should().Equal(HashOf(left)).And.HaveCount(32);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("alias")]
    [InlineData("type")]
    [InlineData("argument")]
    [InlineData("directive")]
    [InlineData("inline")]
    [InlineData("spread")]
    [InlineData("named")]
    [InlineData("metadata")]
    public void ComputeHash_StructuralChange_ChangesHash(string change)
    {
        var builder = Query();
        var before = builder.Definition.ComputeHash();

        _ = change switch
        {
            "name" => builder.AddField("user.email"),
            "alias" => builder.AddField("other:user"),
            "type" => builder.AddField("Int user.age"),
            "argument" => builder.AddField("search", new Dictionary<string, object?> { ["first"] = 1 }, (Dictionary<string, object?>?)null),
            "directive" => builder.AddField("user", b => b.IncludeIf(new Variable("$v", "Boolean!"))),
            "inline" => builder.AddField("user", b => b.OnType("Admin", a => a.AddField("role").IncludeIf(new Variable("$v", "Boolean!")).OnType("Root", r => r.SpreadFragment("F")))),
            "spread" => builder.AddField("user", b => b.SpreadFragment("F")),
            "named" => builder.AddFragment("F", "User", f => f.AddField("id").SpreadFragment("G").OnType("Admin", a => a.AddField("role"))),
            _ => builder.AddField("user", b => b.WithMetadata(new Dictionary<string, object> { ["k"] = "v" })),
        };

        builder.Definition.ComputeHash().Should().NotEqual(before);
    }

    [Fact]
    public void ComputeHash_ReadingEmptyCollections_KeepsHash()
    {
        var builder = Query();
        var before = builder.Definition.ComputeHash();

        _ = builder.Definition.Fields["user"].Metadata;
        _ = builder.Definition.Metadata;

        builder.Definition.ComputeHash().Should().Equal(before);
    }

    [Fact]
    public void ComputeHash_EmptyCollections_MatchAbsentOnes()
    {
        static byte[] Hash(Action<FieldDefinition> prepare)
        {
            var builder = QueryBuilder.CreateDefaultBuilder("Q").AddField("user");
            var user = builder.Definition.Fields["user"];
            _ = builder.Definition.Metadata;
            prepare(user);
            return builder.Definition.ComputeHash();
        }

        var plain = Hash(_ => { });
        var emptied = Hash(user =>
        {
            user._arguments = new SortedDictionary<string, object?>();
            user._fragments = [];
            user._spreadFragments = [];
            user._directives = [];
            user._children = new FieldChildren();
        });

        emptied.Should().Equal(plain);
    }

    [Fact]
    public void ComputeHash_MissingType_DiffersFromDefaultType()
    {
        var typed = QueryBuilder.CreateDefaultBuilder("Q").AddField("user");
        var untyped = QueryBuilder.CreateDefaultBuilder("Q").AddField("user");

        untyped.Definition.Fields["user"].ChangeType(null);

        untyped.Definition.ComputeHash().Should().NotEqual(typed.Definition.ComputeHash());
    }

    [Fact]
    public void ComputeHash_DeclaredVariable_ChangesHash()
    {
        var plain = QueryBuilder.CreateDefaultBuilder("Q").AddField("user");
        var declared = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", new Dictionary<string, object?> { ["id"] = new Variable("$id", "Int") });

        declared.Definition.ComputeHash().Should().NotEqual(plain.Definition.ComputeHash());
    }

    [Fact]
    public void ComputeHash_QueryAndMutationWithSameShape_Differ()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("a");
        var mutation = QueryBuilder.CreateMutationBuilder("Q").AddField("a");

        query.Definition.ComputeHash().Should().NotEqual(mutation.Definition.ComputeHash());
    }

    [Fact]
    public void ComputeHash_LargeQuery_IsStableAfterSmallOne()
    {
        var large = Query(new string('x', 300_000));

        var first = large.Definition.ComputeHash();
        _ = HashOf(1);

        large.Definition.ComputeHash().Should().Equal(first);
    }

    [Fact]
    public void ComputeHash_EmptyDefinition_ReturnsHash()
        => new QueryDefinition("Q").ComputeHash().Should().HaveCount(32);

    [Fact]
    public void ComputeHash_UnserializableValue_Throws()
    {
        var builder = Query((Action)(() => { }));

        var act = () => builder.Definition.ComputeHash();

        act.Should().Throw<NotSupportedException>();
    }
}
