using System;
using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class CallbackPerformanceTests
{
    [Fact]
    public void RepeatedCallbacks_AvoidTemporaryParentsAndChildCollections()
    {
        var callbacks = new Action<FieldBuilder>[10];
        for (var i = 0; i < callbacks.Length; i++)
        {
            var name = $"field{i}";
            callbacks[i] = f => f.AddField(name);
        }

        long Measure()
        {
            var query = QueryBuilder.CreateDefaultBuilder("Q");
            var before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var callback in callbacks) query.AddField("viewer", callback);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            query.Definition.Fields["viewer"].Fields.Should().HaveCount(callbacks.Length);
            return bytes;
        }

        Measure();
        // Includes ten builders and their fields. Nine temporary parent trees push this over 5 KiB.
        Measure().Should().BeLessThan(5 * 1024);
    }

    [Fact]
    public void RepeatedCallback_RetainedBuilderIsBoundToLiveRoot()
    {
        FieldBuilder? retained = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer.id")
            .AddField("viewer", f => retained = f.AddField("name"));

        retained!.Build().Should().BeSameAs(query.Definition.Fields["viewer"]);
        retained.AddField("email");
        retained.Build().Fields.Keys.Should().BeEquivalentTo("id", "name", "email");
    }

    [Fact]
    public void Callback_LateAliasKeepsChildArgumentsOnItsOwnWrite()
    {
        var query = QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("save", f => f.AddField("id"))
            .AddField("save", f => f.AddField("item", new Dictionary<string, object?> { ["id"] = 2 })
                .WithAlias("second"));

        query.Definition.Fields["save"].Fields.Keys.Should().Equal("id");
        query.Definition.Fields["second"].Fields["item"].Arguments.Should().Contain("id", 2);
    }

    [Fact]
    public void Callback_ConflictingUnaliasedRootLeavesPreviousWriteIntact()
    {
        var query = QueryBuilder.CreateMutationBuilder("Archive").AddField("save:archive.id");
        var add = () => query.AddField("save", f => f.AddField("title"));

        add.Should().Throw<InvalidOperationException>();
        query.Definition.Fields["save"].Fields.Keys.Should().Equal("id");
    }

    [Fact]
    public void Callback_MultipleRetainedSiblingsStayBoundAfterMerge()
    {
        FieldBuilder? profile = null, contact = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer.profile.id")
            .AddField("viewer.contact.id")
            .AddField("viewer", v => v.AddField("profile", f => profile = f)
                .AddField("contact", f => contact = f));

        profile!.AddField("name");
        contact!.AddField("email");

        var viewer = query.Definition.Fields["viewer"];
        viewer.Fields["profile"].Fields.Keys.Should().BeEquivalentTo("id", "name");
        viewer.Fields["contact"].Fields.Keys.Should().BeEquivalentTo("id", "email");
    }
}
