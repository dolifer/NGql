using System;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class VariableReadInsideCallbackTests
{
    private static void ReplaceCondition(FieldBuilder field, QueryBuilder query)
    {
        field.Where("x", new Variable("$old", "Int"));
        field.Where("x", new Variable("$new", "Int"));
        _ = query.ToString();
    }

    [Theory]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("retained")]
    public void ToString_InsideCallback_KeepsVariableOfPendingSelection(string scenario)
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q");

        switch (scenario)
        {
            case "root":
                query.AddField("u", u => ReplaceCondition(u, query));
                break;
            case "nested":
                query.AddField("u", u => u.AddField("profile", p => ReplaceCondition(p, query)));
                break;
            default:
                FieldBuilder? retained = null;
                query.AddField("u", u => retained = u);
                retained!.AddField("profile", p => ReplaceCondition(p, query));
                break;
        }

        query.Definition.Variables.Should().ContainSingle().Which.Name.Should().Be("$new");
    }

    [Fact]
    public void Variables_AfterThrowingCallback_ArePrunedAgain()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("u", u => u.Where("x", new Variable("$old", "Int")));

        var add = () => query.AddField("v", _ => throw new NotSupportedException());
        add.Should().Throw<NotSupportedException>();
        query.AddField("u", u => u.Where("x", new Variable("$new", "Int")));

        query.Definition.Variables.Should().ContainSingle().Which.Name.Should().Be("$new");
    }
}
