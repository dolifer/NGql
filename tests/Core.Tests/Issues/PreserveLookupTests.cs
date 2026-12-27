using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class PreserveLookupTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Preserve_ExactResponseKeyWinsOverDifferentCase(int extraFields)
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q").AddField("viewer", viewer =>
        {
            viewer.AddField("FRIEND:colleague.name").AddField("friend.id");
            for (var i = 0; i < extraFields; i++) viewer.AddField($"field{i}");
        });

        var alias = PreservationBuilder.Create(source).Preserve("viewer.FRIEND").Build();
        var plain = PreservationBuilder.Create(source).Preserve("viewer.friend").Build();

        alias.ToString().Should().Contain("FRIEND:colleague").And.NotContain("id");
        plain.ToString().Should().Contain("friend{").And.Contain("id").And.NotContain("colleague");
    }

    [Fact]
    public void PreserveAtPathInRoot_SelectsResponseKeyOverEarlierStorageKey()
    {
        var source = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("me:user.profile.id")
            .AddField("user:viewer.profile.id");

        var result = PreservationBuilder.Create(source).PreserveAtPathInRoot("id", "profile", "user").Build();

        result.ToString().Should().Contain("user:viewer").And.Contain("id").And.NotContain("me:user");
    }

    [Theory]
    [InlineData("second")]
    [InlineData("second.name")]
    public void PreserveAtPath_ResolvesSecondAliasWithoutSwitchingSiblings(string path)
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("viewer", viewer =>
            viewer.AddField("profile", profile => profile
                .AddField("first:friend", f => f.AddField("secret"))
                .AddField("second:friend", f => f.AddField("name"))));

        var result = PreservationBuilder.Create(query).PreserveAtPath(path, "profile").Build();

        result.ToString().Should().Contain("second:friend").And.Contain("name")
            .And.NotContain("first:friend").And.NotContain("secret");
    }

    [Fact]
    public void Preserve_QueryRootResponseKeyWinsOverEarlierUnderlyingName()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("me:user.secret")
            .AddField("user:viewer.name");

        var result = PreservationBuilder.Create(query).Preserve("user").Build();

        result.ToString().Should().Contain("user:viewer").And.Contain("name")
            .And.NotContain("secret").And.NotContain("me:user");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Preserve_PrefersLiveResponseKeyToUnderlyingName(int extraFields)
    {
        FieldBuilder? renamed = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("viewer", viewer =>
        {
            viewer.AddField("first:friend", f => f.AddField("secret"));
            viewer.AddField("colleague", f => renamed = f.AddField("name"));
            for (var i = 0; i < extraFields; i++) viewer.AddField($"field{i}");
            viewer.AddField("second:friend", f => f.AddField("phone"));
        });
        renamed!.WithAlias("friend");

        var result = PreservationBuilder.Create(query).Preserve("viewer.FRIEND", "viewer.second").Build();

        result.ToString().Should().Contain("friend:colleague").And.Contain("name")
            .And.Contain("second:friend").And.Contain("phone").And.NotContain("secret");
    }

    [Fact]
    public void Preserve_WideSelectionFindsPlainFieldsAndKeepsFirstAliasAsNameFallback()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q").AddField("viewer", viewer =>
        {
            viewer.AddField("first:friend", f => f.AddField("name"));
            for (var i = 0; i < 100; i++) viewer.AddField($"field{i}");
            viewer.AddField("second:friend", f => f.AddField("secret"));
        });

        var result = PreservationBuilder.Create(query).Preserve("viewer.friend", "viewer.FIELD99").Build();

        result.ToString().Should().Contain("first:friend").And.Contain("name")
            .And.Contain("field99").And.NotContain("secret").And.NotContain("field98");
    }
}
