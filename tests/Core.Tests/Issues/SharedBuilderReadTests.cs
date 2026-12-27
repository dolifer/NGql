using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class SharedBuilderReadTests
{
    [Fact]
    public void GetPathTo_ConcurrentReadersOfSharedBuilder_GetTheSamePaths()
    {
        var builder = QueryBuilder.CreateDefaultBuilder("Q");
        var nodes = Enumerable.Range(0, 2000).Select(i => $"node{i}").ToArray();
        foreach (var node in nodes) builder.AddField($"root.{node}.leaf{node}");

        for (var round = 0; round < 20; round++)
        {
            var shared = builder.Include(QueryBuilder.CreateDefaultBuilder("Reset"));

            Parallel.For(0, nodes.Length, i => shared.GetPathTo("root", $"leaf{nodes[i]}").Should().Equal("root", nodes[i]));
        }
    }

    [Fact]
    public void Preserve_ConcurrentReadersOfSharedBuilder_RenderTheSameQueries()
    {
        var shared = QueryBuilder.CreateDefaultBuilder("Q");
        for (var i = 0; i < 200; i++) shared.AddField($"root{i}.edges.node.id").AddField($"root{i}.edges.node.name");

        string Render(int i) => PreservationBuilder.Create(shared)
            .PreserveAtPathInRoot("name", "edges.node", $"root{i}")
            .Build()
            .ToString();

        var expected = Enumerable.Range(0, 200).Select(Render).ToArray();
        var rendered = new string[2000];
        Parallel.For(0, rendered.Length, i => rendered[i] = Render(i % 200));

        rendered.Should().Equal(Enumerable.Range(0, 2000).Select(i => expected[i % 200]));
    }
}
