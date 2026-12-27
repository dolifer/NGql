using System;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using NGql.Core;
using NGql.Core.Abstractions;
using NGql.Core.Builders;

namespace Benchmarks.Benchmarks;

[MemoryDiagnoser]
public class QueryHashBenchmark
{
    public enum QueryShape { Small, Nested, Wide100, Wide1000 }

    [Params(QueryShape.Small, QueryShape.Nested, QueryShape.Wide100, QueryShape.Wide1000)]
    public QueryShape Shape { get; set; }

    private QueryDefinition _query = null!;
    private readonly byte[] _destination = new byte[32];

    [GlobalSetup]
    public void Setup()
    {
        _query = Shape switch
        {
            QueryShape.Small => QueryBuilder.CreateDefaultBuilder("Q").AddField("user.id").AddField("user.name").Definition,
            QueryShape.Nested => NestedBuilder().Definition,
            QueryShape.Wide100 => Wide(100),
            _ => Wide(1000),
        };
        Validate(_query);
    }

    internal static QueryBuilder NestedBuilder() => QueryBuilder.CreateDefaultBuilder("Q")
        .AddFragment("Details", "User", f => f.AddField("id").AddField("name"))
        .AddField("user", new Dictionary<string, object?> { ["id"] = new Variable("$id", "ID!") },
            user => user.SpreadFragment("Details")
                .AddField("posts", posts => posts.Where("first", 10)
                    .IncludeIf(new Variable("$show", "Boolean!"))
                    .AddField("edges.node.id").AddField("edges.node.title")))
        .WithMetadata(new Dictionary<string, object> { ["source"] = "client" });

    private static QueryDefinition Wide(int count)
    {
        var builder = QueryBuilder.CreateDefaultBuilder("Q");
        for (var i = 0; i < count; i++) builder.AddField($"user.field{i}");
        return builder.Definition;
    }

    internal static void Validate(QueryDefinition query)
    {
        Span<byte> destination = stackalloc byte[32];
        var hash = query.ComputeHash();
        if (!query.TryComputeHash(destination, out var written) ||
            written != hash.Length || !destination.SequenceEqual(hash))
            throw new InvalidOperationException("The span digest must match the array digest.");
        query.GetQueryHash().CopyTo(destination);
        if (!destination.SequenceEqual(hash))
            throw new InvalidOperationException("The value digest must match the array digest.");
    }

    [Benchmark]
    public int RecordGetHashCode() => _query.GetHashCode();

    [Benchmark]
    public byte[] StructuralComputeHash() => _query.ComputeHash();

    [Benchmark]
    public bool StructuralTryComputeHash() => _query.TryComputeHash(_destination, out _);

    [Benchmark]
    public QueryHash StructuralGetQueryHash() => _query.GetQueryHash();
}

// Each operation creates a fresh definition, even after thread-local buffers are warm.
[MemoryDiagnoser]
public class QueryHashFirstUseBenchmark
{
    private readonly byte[] _destination = new byte[32];

    [GlobalSetup]
    public void Setup() => QueryHashBenchmark.Validate(QueryHashBenchmark.NestedBuilder().Definition);

    [Benchmark(Baseline = true)]
    public QueryDefinition BuildNestedOnly() => QueryHashBenchmark.NestedBuilder().Definition;

    [Benchmark]
    public byte[] BuildNestedAndHash() => QueryHashBenchmark.NestedBuilder().Definition.ComputeHash();

    [Benchmark]
    public bool BuildNestedAndTryHash() => QueryHashBenchmark.NestedBuilder().Definition.TryComputeHash(_destination, out _);

    [Benchmark]
    public QueryHash BuildNestedAndGetQueryHash() => QueryHashBenchmark.NestedBuilder().GetQueryHash();
}
