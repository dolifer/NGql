using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Abstractions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class FieldBuilderArgumentTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstWhere_OnRoot_KeepsFilterAndSelection(bool filterFirst)
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("users", users =>
        {
            if (filterFirst) users.Where("limit", 1).AddField("id");
            else users.AddField("id").Where("limit", 1);
        });

        query.ToString().Should().Be("""
            query Q{
                users(limit:1){
                    id
                }
            }
            """);
    }

    [Fact]
    public void FirstWhere_OnCapturedBuilder_UpdatesFieldAndDeclaresVariable()
    {
        FieldBuilder? captured = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer.orders", orders => captured = orders.AddField("status"));

        captured!.Where("id", new Variable("$id", "ID!"));

        query.ToString().Should().Be(OrdersQuery);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestedField_WithArguments_DeclaresVariable(bool useLambda)
    {
        var args = new Dictionary<string, object?> { ["id"] = new Variable("$id", "ID!") };
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("viewer", viewer =>
        {
            if (useLambda) viewer.AddField("orders", args, orders => orders.AddField("status"));
            else viewer.AddField("orders", args, new[] { "status" });
        });

        query.ToString().Should().Be(OrdersQuery);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestedFieldDefinition_DeclaresVariable(bool useLambda)
    {
        var field = new FieldDefinition("name", "String", null,
            new Dictionary<string, object?> { ["locale"] = new Variable("$locale", "String!") });
        var query = QueryBuilder.CreateDefaultBuilder("Q");
        if (useLambda) query.AddField("viewer", viewer => viewer.AddField(field));
        else query.AddField("viewer", new[] { field });

        query.ToString().Should().Be("""
            query Q($locale:String!){
                viewer{
                    name(locale:$locale)
                }
            }
            """);
    }

    private const string OrdersQuery = """
        query Q($id:ID!){
            viewer{
                orders(id:$id){
                    status
                }
            }
        }
        """;
}
