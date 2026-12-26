using System;
using BenchmarkDotNet.Attributes;
using NGql.Core.Builders;

namespace Benchmarks.Benchmarks;

[MemoryDiagnoser]
public class CallbackBenchmark
{
    private readonly Action<FieldBuilder>[] _callbacks = new Action<FieldBuilder>[10];
    private readonly string[] _paths = new string[10];

    [GlobalSetup]
    public void Setup()
    {
        for (var i = 0; i < _paths.Length; ++i)
        {
            var name = $"field{i}";
            _paths[i] = $"viewer.{name}";
            _callbacks[i] = field => field.AddField(name);
        }

        if (NestedCallbacks().ToString() != NestedPaths().ToString() ||
            RepeatedCallbacks().ToString() != RepeatedPaths().ToString())
            throw new InvalidOperationException("Query construction workloads must produce matching selections.");

        if (MutationAliasPath() != MutationWithAlias())
            throw new InvalidOperationException("Mutation workloads must produce matching aliases and selections.");
    }

    [Benchmark]
    public string MutationAliasPath() =>
        QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("first:archivePost.id")
            .ToString();

    [Benchmark]
    public string MutationWithAlias() =>
        QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("archivePost", static f => f.WithAlias("first").AddField("id"))
            .ToString();

    [Benchmark]
    public QueryBuilder NestedCallbacks() =>
        QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer", static v => v.AddField("id")
                .AddField("profile", static p => p.AddField("name").AddField("email")));

    [Benchmark]
    public QueryBuilder NestedPaths() =>
        QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer.id")
            .AddField("viewer.profile.name")
            .AddField("viewer.profile.email");

    [Benchmark]
    public QueryBuilder RepeatedCallbacks()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q");
        foreach (var callback in _callbacks) query.AddField("viewer", callback);
        return query;
    }

    [Benchmark]
    public QueryBuilder RepeatedPaths()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q");
        foreach (var path in _paths) query.AddField(path);
        return query;
    }
}
