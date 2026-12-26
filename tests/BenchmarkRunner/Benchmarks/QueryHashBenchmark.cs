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
            QueryShape.Nested => Nested(),
            QueryShape.Wide100 => Wide(100),
            _ => Wide(1000),
        };
        Validate(_query);
    }

    internal static QueryDefinition Nested() => QueryBuilder.CreateDefaultBuilder("Q")
        .AddFragment("Details", "User", f => f.AddField("id").AddField("name"))
        .AddField("user", new Dictionary<string, object?> { ["id"] = new Variable("$id", "ID!") },
            user => user.SpreadFragment("Details")
                .AddField("posts", posts => posts.Where("first", 10)
                    .IncludeIf(new Variable("$show", "Boolean!"))
                    .AddField("edges.node.id").AddField("edges.node.title")))
        .WithMetadata(new Dictionary<string, object> { ["source"] = "client" })
        .Definition;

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
            throw new InvalidOperationException("Both structural hash APIs must produce the same digest.");
    }

    [Benchmark]
    public int RecordGetHashCode() => _query.GetHashCode();

    [Benchmark]
    public byte[] StructuralComputeHash() => _query.ComputeHash();

    [Benchmark]
    public bool StructuralTryComputeHash() => _query.TryComputeHash(_destination, out _);
}

// Each operation creates a fresh definition, even after thread-local buffers are warm.
[MemoryDiagnoser]
public class QueryHashFirstUseBenchmark
{
    private readonly byte[] _destination = new byte[32];

    [GlobalSetup]
    public void Setup() => QueryHashBenchmark.Validate(QueryHashBenchmark.Nested());

    [Benchmark(Baseline = true)]
    public QueryDefinition BuildNestedOnly() => QueryHashBenchmark.Nested();

    [Benchmark]
    public byte[] BuildNestedAndHash() => QueryHashBenchmark.Nested().ComputeHash();

    [Benchmark]
    public bool BuildNestedAndTryHash() => QueryHashBenchmark.Nested().TryComputeHash(_destination, out _);
}
