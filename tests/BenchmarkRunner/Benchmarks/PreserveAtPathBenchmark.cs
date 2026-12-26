using System;
using BenchmarkDotNet.Attributes;
using NGql.Core.Builders;

namespace Benchmarks.Benchmarks;

[MemoryDiagnoser]
public class PreserveAtPathBenchmark
{
    private const string Node = "edges.node";
    private readonly string[] _fields = new string[64];
    private QueryBuilder _source = null!;

    [GlobalSetup]
    public void Setup()
    {
        _source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("users.edges.node.playerId")
            .AddField("users.edges.node.privateField");
        for (var i = 0; i < _fields.Length; i++)
        {
            _fields[i] = $"field{i}";
            _source.AddField($"users.edges.node.{_fields[i]}");
        }

        Verify(DirectDuplicates(), 0, true);
        Verify(InterleavedDuplicates(), _fields.Length / 2, true);
        Verify(UniqueOnly(), _fields.Length, false);
    }

    private void Verify(PreservationBuilder actual, int fieldCount, bool includeId)
    {
        var expected = PreservationBuilder.Create(_source);
        if (includeId) expected.Preserve("users.edges.node.playerId");
        for (var i = 0; i < fieldCount; i++)
            expected.Preserve($"users.edges.node.{_fields[i]}");
        if (actual.Build().ToString() != expected.Build().ToString())
            throw new InvalidOperationException("Unexpected PreserveAtPath projection.");
    }

    // Each workload collects 64 requests. Materializing the projection is outside the measurement.
    [Benchmark]
    public PreservationBuilder DirectDuplicates()
    {
        var builder = PreservationBuilder.Create(_source);
        for (var i = 0; i < _fields.Length; i++)
            builder.PreserveAtPath("playerId", Node);
        return builder;
    }

    [Benchmark]
    public PreservationBuilder InterleavedDuplicates()
    {
        var builder = PreservationBuilder.Create(_source);
        for (var i = 0; i < _fields.Length / 2; i++)
            builder.PreserveAtPath("playerId", Node).PreserveAtPath(_fields[i], Node);
        return builder;
    }

    [Benchmark]
    public PreservationBuilder UniqueOnly()
    {
        var builder = PreservationBuilder.Create(_source);
        foreach (var field in _fields)
            builder.PreserveAtPath(field, Node);
        return builder;
    }
}
