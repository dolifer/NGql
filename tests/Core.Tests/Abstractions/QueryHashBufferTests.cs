using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Abstractions;

public class QueryHashBufferTests
{
    internal static QueryBuilder NestedBuilder() => QueryBuilder.CreateDefaultBuilder("Q")
        .AddFragment("Details", "User", f => f.AddField("id").AddField("name"))
        .AddField("user", new Dictionary<string, object?> { ["id"] = new Variable("$id", "ID!") },
            user => user.SpreadFragment("Details")
                .AddField("posts", posts => posts.Where("first", 10)
                    .IncludeIf(new Variable("$show", "Boolean!"))
                    .AddField("edges.node.id").AddField("edges.node.title")))
        .WithMetadata(new Dictionary<string, object> { ["source"] = "client" });

    private static byte[] WarmHash(QueryDefinition query)
    {
        // Exercise the initial traversal, cursor creation and reuse on the same definition.
        var original = query.ComputeHash();
        query.ComputeHash().Should().Equal(original);
        query.ComputeHash().Should().Equal(original);
        return original;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public void TryComputeHash_ShortBuffer_RejectsBeforeSerializationAndLeavesBufferUntouched(int size)
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .WithMetadata(new Dictionary<string, object> { ["unsupported"] = (Action)(() => { }) })
            .Definition;
        Span<byte> buffer = stackalloc byte[32];
        buffer.Fill(0xA5);

        query.TryComputeHash(buffer[..size], out var written).Should().BeFalse();

        written.Should().Be(0);
        buffer.ToArray().Should().OnlyContain(b => b == 0xA5);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void TryComputeHash_WritesOnlyTheOriginalDigest(int size)
    {
        var query = NestedBuilder().Definition;
        Span<byte> buffer = stackalloc byte[64];
        buffer.Fill(0xA5);

        query.TryComputeHash(buffer[..size], out var written).Should().BeTrue();

        written.Should().Be(32);
        // Captured from ComputeHash on adaa7c7 before the allocation changes.
        Convert.ToHexString(buffer[..written]).Should().Be("D726A06BFAD4572A2B565D7149FC586B6C9F7007E0D4762741B843688B2B59C4");
        query.ComputeHash().Should().Equal(buffer[..written].ToArray());
        buffer[written..].ToArray().Should().OnlyContain(b => b == 0xA5);
    }

    [Fact]
    public void ComputeHash_PreservesSortedDeclarationsAndArgumentsAndMetadataInsertionOrder()
    {
        var arguments = new Dictionary<string, object?>
        {
            ["z"] = new Variable("$z", "Int"),
            ["a"] = new Variable("$a", "Int"),
            ["m"] = new Variable("$m", "Int"),
        };
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", arguments)
            .WithMetadata(new Dictionary<string, object> { ["z"] = true, ["a"] = 3 })
            .Definition;

        // Original digest with three declarations inserted out of order.
        Convert.ToHexString(WarmHash(query)).Should().Be("BD785CF68198DD172F134FB1272C479822DE3B555609FA1094E587ECA64A30C2");
    }

    [Fact]
    public void TryComputeHash_SeesReplacementsAndKeepsEarlierReturnedArraysIntact()
    {
        var builder = QueryBuilder.CreateDefaultBuilder("Q").AddField("user", u => u.Where("id", 1));
        var query = builder.Definition;
        var variables = query.Variables;
        variables.Add(new Variable("$a", "Int"));
        variables.Add(new Variable("$middle", "Int"));
        variables.Add(new Variable("$z", "Int"));
        var original = WarmHash(query);
        var copy = original.AsSpan().ToArray();
        Span<byte> buffer = stackalloc byte[32];

        variables.Remove(new Variable("$middle", "Int")).Should().BeTrue();
        variables.Add(new Variable("$MIDDLE", "Int"));
        query.TryComputeHash(buffer, out _).Should().BeTrue();
        buffer.SequenceEqual(original).Should().BeFalse();
        builder.AddField("user", u => u.Where("id", 2));
        buffer.SequenceEqual(query.ComputeHash()).Should().BeFalse();
        original.Should().Equal(copy);
    }

    [Fact]
    public void ComputeHash_SeesInPlaceSortedMapChangesAfterEnumeration()
    {
        var map = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .WithMetadata(new Dictionary<string, object> { ["map"] = map }).Definition;
        var empty = WarmHash(query);
        map["a"] = 0;
        map["key"] = 1;
        map["z"] = 3;
        var initial = WarmHash(query);
        initial.Should().NotEqual(empty);
        map["key"] = 2;
        var changed = WarmHash(query);
        changed.Should().NotEqual(initial);
        map.Remove("key");
        map["KEY"] = 2;
        query.ComputeHash().Should().NotEqual(changed);
        map.Clear();
        query.ComputeHash().Should().Equal(empty);
    }

    [Fact]
    public void ComputeHash_NonGenericMap_EncodesKeysAndValues()
    {
        static byte[] Hash(object map) => QueryBuilder.CreateDefaultBuilder("Q")
            .WithMetadata(new Dictionary<string, object> { ["nested"] = map }).Definition.ComputeHash();

        Hash(new Hashtable { [1] = "value" }).Should().Equal(Hash(new Dictionary<string, object?> { ["1"] = "value" }));
    }

    [Fact]
    public void TryComputeHash_ConcurrentReaders_ProduceIndependentDigests()
    {
        var query = NestedBuilder().Definition;
        var expected = WarmHash(query);
        Parallel.For(0, 128, _ =>
        {
            Span<byte> buffer = stackalloc byte[32];
            query.TryComputeHash(buffer, out var written).Should().BeTrue();
            buffer[..written].ToArray().Should().Equal(expected);
        });
    }

    public sealed class Tag(Func<byte[]> digest)
    {
        public byte[] Digest => digest();
    }

    [Fact]
    public void TryComputeHash_ReentrantMetadataGetter_DoesNotCorruptOuterQuery()
    {
        static QueryDefinition WithDigest(Func<byte[]> digest) => QueryBuilder.CreateDefaultBuilder("Q")
            .WithMetadata(new Dictionary<string, object> { ["tag"] = new Tag(digest) }).Definition;

        var inner = NestedBuilder().Definition;
        var digest = inner.ComputeHash();
        var expected = WithDigest(() => digest).ComputeHash();
        Span<byte> actual = stackalloc byte[32];

        WithDigest(inner.ComputeHash).TryComputeHash(actual, out _).Should().BeTrue();
        actual.ToArray().Should().Equal(expected);
    }

    [Fact]
    public void TryComputeHash_WarmNestedQuery_DoesNotAllocate()
    {
        var query = NestedBuilder().Definition;
        Span<byte> buffer = stackalloc byte[32];
        // A one-off hash skips the cache. The second call prepares reusable cursors.
        query.TryComputeHash(buffer, out _).Should().BeTrue();
        query.TryComputeHash(buffer, out _).Should().BeTrue();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) query.TryComputeHash(buffer, out _);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.Should().Be(0);
        buffer.ToArray().Should().Equal(query.ComputeHash());
    }
}
