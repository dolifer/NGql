using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class OperationRenderingTests
{
    [Fact]
    public void Mutation_AllOutputsKeepRootOrderAndStillSortChildren()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("Workflow")
            .AddField("publishPost.title")
            .AddField("publishPost.id")
            .AddField("archivePost")
            .AddField("again:saveDraft");
        var expected = """
            mutation Workflow{
                publishPost{
                    id
                    title
                }
                archivePost
                again:saveDraft
            }
            """;

        var text = new StringBuilder();
        using var writer = new StringWriter();
        var bytes = new ArrayBufferWriter<byte>();
        mutation.AppendTo(text);
        mutation.WriteTo(writer);
        mutation.WriteUtf8(bytes);

        mutation.ToString().Should().Be(expected);
        text.ToString().Should().Be(expected);
        writer.ToString().Should().Be(expected);
        Encoding.UTF8.GetString(bytes.WrittenSpan).Should().Be(expected);
    }

    [Fact]
    public void ClassicMutation_PreservesRootOrder()
    {
        var mutation = new Mutation("Workflow").Select("publishPost", "archivePost");

        mutation.ToString().Should().Be("""
            mutation Workflow{
                publishPost
                archivePost
            }
            """);
    }

    [Theory]
    [InlineData("include")]
    [InlineData("skip")]
    public void ReplacedCondition_DropsOnlyTheUnusedVariable(string name)
    {
        var a = new Variable("$a", "Boolean!");
        var b = new Variable("$b", "Boolean!");
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("x", f =>
            {
                if (name == "include") f.IncludeIf(a).IncludeIf(b);
                else f.SkipIf(a).SkipIf(b);
            });

        query.ToString().Should().Be($$"""
            query Q($b:Boolean!){
                x @{{name}}(if:$b)
            }
            """);
    }

    [Fact]
    public void ReplacedCondition_KeepsVariablesUsedElsewhereAndExplicitDeclarations()
    {
        var a = new Variable("$a", "Boolean!");
        var b = new Variable("$b", "Boolean!");
        var explicitVariable = new Variable("$manual", "Boolean!");
        var query = QueryBuilder.CreateDefaultBuilder("Q");
        query.Definition.Variables.Add(explicitVariable);
        query.AddField("x", f => f.IncludeIf(a).IncludeIf(b))
            .AddField("y", f => f.SkipIf(explicitVariable).SkipIf(b))
            .AddField("z", new Dictionary<string, object?> { ["active"] = a });

        query.ToString().Should().StartWith("query Q($a:Boolean!, $b:Boolean!, $manual:Boolean!){");
    }

    [Fact]
    public void ReplacedCondition_InsideInlineFragment_DoesNotLeakIntoMergedQuery()
    {
        var a = new Variable("$a", "Boolean!");
        var b = new Variable("$b", "Boolean!");
        var source = QueryBuilder.CreateDefaultBuilder("Source")
            .AddField("viewer", v => v.OnType("Admin", f => f
                .Directive("include", new Dictionary<string, object?> { ["if"] = a })
                .IncludeIf(b).AddField("id")));

        var merged = QueryBuilder.CreateDefaultBuilder("Q").Include(source);
        merged.ToString().Should().StartWith("query Q($b:Boolean!){")
            .And.Contain("... on Admin @include(if:$b)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacedCondition_PreservesBareStringReferenceElsewhere(bool before)
    {
        var a = new Variable("$a", "Boolean");
        var b = new Variable("$b", "Boolean!");
        var query = QueryBuilder.CreateDefaultBuilder("Q");
        if (before) query.AddField("x", f => f.SkipIf("$a"));
        query.AddField("y", f => f.IncludeIf(a).IncludeIf(b));
        if (!before) query.AddField("x", f => f.SkipIf("$a"));

        query.ToString().Should().StartWith("query Q($a:Boolean, $b:Boolean!){");
    }

    [Fact]
    public void ReplacedCondition_AfterInclude_PrunesOnlyImportedAutomaticDeclaration()
    {
        var a = new Variable("$a", "Boolean!");
        var b = new Variable("$b", "Boolean!");
        var source = QueryBuilder.CreateDefaultBuilder("Source").AddField("x", f => f.IncludeIf(a));
        source.Definition.Variables.Add(new Variable("$manual", "Int"));
        var query = QueryBuilder.CreateDefaultBuilder("Q").Include(source)
            .AddField("x", f => f.IncludeIf(b));

        query.ToString().Should().StartWith("query Q($b:Boolean!, $manual:Int){");
        source.ToString().Should().StartWith("query Source($a:Boolean!, $manual:Int){");
    }

    [Fact]
    public void Where_OverwrittenVariable_RemovesOnlyStaleDeclaration()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("x", f => f.Where("id", new Variable("$id", "ID!")).Where("id", 1));

        query.Variables.Should().BeEmpty();
        query.ToString().Should().Be("""
            query Q{
                x(id:1)
            }
            """);
    }
}
