using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Abstractions;

public class QueryHashValueTests
{
    [Fact]
    public void FreshNestedQueries_AllocateOnlyTheRequestedResultArray()
    {
        // Warm the thread's encoder on a separate instance. Each measurement is the
        // first hash of a different query, excluding the cost of building that query.
        Span<byte> digest = stackalloc byte[QueryHash.SizeInBytes];
        var warmup = QueryHashBufferTests.NestedBuilder();
        var expected = warmup.GetQueryHash();
        warmup.Definition.TryComputeHash(digest, out _).Should().BeTrue();
        warmup.Definition.ComputeHash().Should().Equal(digest.ToArray());
        var builder = QueryHashBufferTests.NestedBuilder();
        var spanQuery = QueryHashBufferTests.NestedBuilder().Definition;
        var arrayQuery = QueryHashBufferTests.NestedBuilder().Definition;

        var start = GC.GetAllocatedBytesForCurrentThread();
        var value = builder.GetQueryHash();
        var afterValue = GC.GetAllocatedBytesForCurrentThread();
        var success = spanQuery.TryComputeHash(digest, out var written);
        var afterSpan = GC.GetAllocatedBytesForCurrentThread();
        var array = arrayQuery.ComputeHash();
        var afterArray = GC.GetAllocatedBytesForCurrentThread();
        var control = new byte[QueryHash.SizeInBytes];
        var afterControl = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(control);

        (afterValue - start).Should().Be(0);
        (afterSpan - afterValue).Should().Be(0);
        (afterArray - afterSpan).Should().Be(afterControl - afterArray);
        value.Should().Be(expected);
        success.Should().BeTrue();
        written.Should().Be(QueryHash.SizeInBytes);
        digest.ToArray().Should().Equal(array);
    }

    [Fact]
    public void GetQueryHash_UsesValueEqualityAndRemainsAValidKeyAfterEdits()
    {
        static QueryBuilder User() => QueryBuilder.CreateDefaultBuilder("Q").AddField("user.id");
        var builder = User();
        var key = builder.GetQueryHash();
        var cache = new Dictionary<QueryHash, string> { [key] = "cached" };

        builder.Definition.GetQueryHash().Should().Be(key);
        builder.AddField("user.name");

        var equivalent = User().GetQueryHash();
        (key == equivalent).Should().BeTrue();
        cache[equivalent].Should().Be("cached");
        (key != builder.GetQueryHash()).Should().BeTrue();
        cache.Should().NotContainKey(builder.GetQueryHash());
    }

    [Fact]
    public void QueryHash_StoresAndComparesAll32BytesWithoutReferences()
    {
        Unsafe.SizeOf<QueryHash>().Should().Be(32);
        RuntimeHelpers.IsReferenceOrContainsReferences<QueryHash>().Should().BeFalse();
        Span<byte> source = stackalloc byte[QueryHash.SizeInBytes];
        source.Clear();
        for (var i = 0; i < source.Length; i++)
        {
            source[i] = 1;
            var hash = new QueryHash(source);
            source[i] = 0;
            hash.Should().NotBe(default(QueryHash));
        }
    }

    [Theory]
    [InlineData(32)]
    [InlineData(40)]
    public void GetQueryHash_BytesAndTextMatchComputeHash(int size)
    {
        var builder = QueryBuilder.CreateMutationBuilder("M").AddField("first:archive.id");
        var expected = builder.Definition.ComputeHash();
        var value = builder.GetQueryHash();
        Span<byte> destination = stackalloc byte[40];
        destination.Fill(0xA5);

        value.CopyTo(destination[..size]);

        destination[..32].ToArray().Should().Equal(expected);
        destination[32..].ToArray().Should().OnlyContain(b => b == 0xA5);
        value.ToString().Should().Be(Convert.ToHexString(expected));
    }

    [Fact]
    public void CopyTo_RejectsShortBufferWithoutPartialWrites()
    {
        var value = QueryBuilder.CreateDefaultBuilder("Q").AddField("user.id").GetQueryHash();
        var destination = new byte[QueryHash.SizeInBytes - 1];
        Action copy = () => value.CopyTo(destination);
        copy.Should().Throw<ArgumentException>().WithParameterName("destination");
        destination.Should().OnlyContain(b => b == 0);
    }
}
