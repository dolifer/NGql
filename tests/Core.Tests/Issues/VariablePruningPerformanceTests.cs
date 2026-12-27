using System;
using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class VariablePruningPerformanceTests
{
    [Fact]
    public void ReadingUnchangedVariables_DoesNotAllocate()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", f => f.Where("id", new Variable("$id", "ID!")));
        var variables = query.Definition.Variables;

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) _ = query.Definition.Variables;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.Should().Be(0);
        variables.Should().ContainSingle();
    }

    [Fact]
    public void SinglePromotion_DoesNotAllocateTrackingCollection()
    {
        var variable = new Variable("$id", "ID!");
        var arguments = new Dictionary<string, object?> { ["id"] = variable };
        var scalar = new Dictionary<string, object?> { ["id"] = 42 };

        static long Measure(Dictionary<string, object?> values)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
                QueryBuilder.CreateDefaultBuilder("Q").AddField("user", values);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
        }

        _ = Measure(arguments);
        _ = Measure(scalar);

        // Allow the sorted declaration node. Tracking a promoted variable can reuse its existing box.
        (Measure(arguments) - Measure(scalar)).Should().BeLessThan(96);
    }

    [Fact]
    public void Merge_ExplicitDeclarationOverridesASinglePromotion()
    {
        var id = new Variable("$id", "ID!");
        var explicitQuery = QueryBuilder.CreateDefaultBuilder("Part");
        explicitQuery.Definition.Variables.Add(id);
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", f => f.Where("id", id))
            .Include(explicitQuery)
            .AddField("user", f => f.Where("id", 42));

        query.Definition.Variables.Should().Equal(id);
    }

    [Fact]
    public void Merge_MultiplePromotionsRetainLiveAndExplicitVariables()
    {
        var id = new Variable("$id", "ID!");
        var cursor = new Variable("$cursor", "String");
        var enabled = new Variable("$enabled", "Boolean!");
        var source = QueryBuilder.CreateDefaultBuilder("Part")
            .AddField("users", f => f.Where("id", id).Where("after", cursor).IncludeIf(enabled));
        var explicitQuery = QueryBuilder.CreateDefaultBuilder("Explicit");
        explicitQuery.Definition.Variables.Add(id);

        var target = QueryBuilder.CreateDefaultBuilder("All").Include(source).Include(explicitQuery)
            .AddField("users", f => f.Where("id", 42).Where("after", "end"));

        target.Definition.Variables.Should().BeEquivalentTo(new[] { id, enabled });
        source.Definition.Variables.Should().BeEquivalentTo(new[] { id, cursor, enabled });
    }
}
