using System;
using System.Collections.Generic;
using FluentAssertions;
using NGql.Core.Builders;
using Xunit;

namespace NGql.Core.Tests.Issues;

public class FluentAliasTests
{
    [Fact]
    public void DottedAlias_PromotesExistingLeafAndPreservesChildType()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer.profile")
            .AddField("viewer.profile.ID id", f => f.WithAlias("key"));

        var profile = query.Definition.Fields["viewer"].Fields["profile"];
        profile.Type.Should().Be(Constants.ObjectFieldType);
        profile.Fields["id"].Type.Should().Be("ID");
        query.ToString().Should().Contain("key:id");
    }

    [Fact]
    public void RepeatedMutationAlias_MergesMetadataOnlyIntoTheMatchingWrite()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("M")
            .AddField("save", f => f.WithAlias("first").WithMetadata(
                new Dictionary<string, object> { ["source"] = "ui", ["revision"] = 1 }))
            .AddField("save", f => f.WithAlias("second").WithMetadata(
                new Dictionary<string, object> { ["revision"] = 3 }))
            .AddField("save", f => f.WithMetadata(
                new Dictionary<string, object> { ["revision"] = 2 }).WithAlias("first"));

        var fields = mutation.Definition.Fields;
        fields["first"].Metadata.Should().Contain("source", "ui").And.Contain("revision", 2);
        fields["second"].Metadata.Should().ContainSingle().Which.Value.Should().Be(3);
        mutation.ToString().Should().NotContain("revision");
    }

    [Fact]
    public void StandaloneBuilder_RepeatedDottedAliasMergesSelections()
    {
        var builder = FieldBuilder.Create([], "viewer")
            .AddField("profile.contact", f => f.WithAlias("home").AddField("email"))
            .AddField("profile.contact", f => f.WithAlias("home").AddField("phone"));

        var contact = builder.Build().Fields["profile"].Fields["contact"];
        contact.Alias.Should().Be("home");
        contact.Fields.Keys.Should().BeEquivalentTo("email", "phone");
    }

    [Fact]
    public void Mutation_FluentAliasesKeepArgumentsAndSelectionsSeparate()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("archivePost", new Dictionary<string, object?> { ["id"] = 1 }, new[] { "status" })
            .AddField("archivePost", new Dictionary<string, object?> { ["id"] = 2 },
                f => f.AddField("title").WithAlias("z").AddField("id"))
            .AddField("archivePost", f => f.WithAlias("Z").Where("id", 3).AddField("name"))
            .AddField("z:archivePost.author")
            .AddField("archivePost", f => f.WithAlias("z").AddField("date"));

        mutation.Definition.Fields.Keys.Should().Equal("archivePost", "z", "Z");
        mutation.ToString().Should().Be("""
            mutation Archive{
                archivePost(id:1){
                    status
                }
                z:archivePost(id:2){
                    author
                    date
                    id
                    title
                }
                Z:archivePost(id:3){
                    name
                }
            }
            """);
    }

    [Fact]
    public void FluentAliases_MatchExplicitAliasesAcrossIncludeAndPreserve()
    {
        var source = QueryBuilder.CreateMutationBuilder("Archive")
            .AddField("archivePost", f => f.WithAlias("second").AddField("id"))
            .AddField("archivePost", f => f.WithAlias("first").AddField("name"))
            .AddField("archivePost", f => f.AddField("status"));
        var target = QueryBuilder.CreateMutationBuilder("Combined")
            .AddField("second:archivePost.title").Include(source);

        source.GetPathTo("Archive").Should().Equal("second");
        target.ToString().Should().Contain("second:archivePost{\n        id\n        title")
            .And.Contain("first:archivePost").And.Contain("archivePost{\n        status");
        PreservationBuilder.Create(target).Preserve("first.name").Build().ToString()
            .Should().Contain("first:archivePost").And.NotContain("second").And.NotContain("status");
    }

    [Fact]
    public void QueryAndNestedFields_KeepSelectionsBeforeAndAfterWithAlias()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer", viewer => viewer.WithType("Viewer").AddField("id").WithAlias("me")
                .AddField("profile", f => f.WithAlias("a").Where("id", 1).AddField("email"))
                .AddField("profile", f => f.AddField("name").WithAlias("b").Where("id", 2))
                .AddField("profile", f => f.WithAlias("a").AddField("phone")));

        query.GetPathTo("Q").Should().Equal("me");
        query.ToString().Should().Be("""
            query Q{
                me:viewer{
                    a:profile(id:1){
                        email
                        phone
                    }
                    b:profile(id:2){
                        name
                    }
                    id
                }
            }
            """);
    }

    [Fact]
    public void Query_SeparateAliasesKeepSelectionsAndArguments()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", u => u.WithAlias("one").Where("id", 1).AddField("name"))
            .AddField("user", u => u.AddField("email").WithAlias("two").Where("id", 2))
            .AddField("two:user.phone")
            .AddField("user", u => u.WithAlias("one").AddField("id"));

        query.ToString().Should().Be("""
            query Q{
                one:user(id:1){
                    id
                    name
                }
                two:user(id:2){
                    email
                    phone
                }
            }
            """);
    }

    [Fact]
    public void CapturedDottedCallback_StaysOnTheNestedFieldAfterMerge()
    {
        FieldBuilder? captured = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer.profile.settings.locale")
            .AddField("viewer", v => v.AddField("locale")
                .AddField("profile.settings.locale", l => captured = l));

        captured!.WithAlias("language");

        query.ToString().Should().Be("""
            query Q{
                viewer{
                    locale
                    profile{
                        settings{
                            language:locale
                        }
                    }
                }
            }
            """);
    }

    [Fact]
    public void RetainedQueryAliases_RenameOnlyTheMatchingRootAndFreeItsOldKey()
    {
        FieldBuilder? first = null;
        FieldBuilder? second = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", f => first = f.WithAlias("one").AddField("id"))
            .AddField("user", f => second = f.WithAlias("two").AddField("email"));

        first!.WithAlias("main");
        second!.WithAlias("three");
        query.AddField("two:user.phone");

        query.Definition.Fields.Keys.Should().Equal("user", "three", "two");
        query.GetPathTo("Q").Should().Equal("main");
        query.ToString().Should().Be("""
            query Q{
                main:user{
                    id
                }
                three:user{
                    email
                }
                two:user{
                    phone
                }
            }
            """);
    }

    [Fact]
    public void RetainedQueryAlias_CannotOverwriteTheFirstResponseKey()
    {
        FieldBuilder? retained = null;
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("user", f => f.WithAlias("one").AddField("id"))
            .AddField("user", f => retained = f.WithAlias("two").AddField("email"));
        var before = query.ToString();

        var rename = () => retained!.WithAlias("one");

        rename.Should().Throw<InvalidOperationException>();
        query.ToString().Should().Be(before);
    }

    [Fact]
    public void RepeatedAlias_UpdatesLiveNestedBuilderAndPrunesReplacedArgument()
    {
        FieldBuilder? child = null;
        var mutation = QueryBuilder.CreateMutationBuilder("M")
            .AddField("archivePost", f => f.WithAlias("first")
                .AddField("owner", o => o.Where("id", new Variable("$old", "ID!")).AddField("name")))
            .AddField("archivePost", f => f.WithAlias("first")
                .AddField("owner", o => child = o.Where("id", new Variable("$new", "ID!"))));

        child!.AddField("email");

        mutation.ToString().Should().Be("""
            mutation M($new:ID!){
                first:archivePost{
                    owner(id:$new){
                        email
                        name
                    }
                }
            }
            """);
    }

    [Fact]
    public void WithAlias_OnDottedField_KeepsBothSiblings()
    {
        var query = QueryBuilder.CreateDefaultBuilder("Q")
            .AddField("viewer.profile", f => f.WithAlias("first").AddField("id"))
            .AddField("viewer.profile", f => f.AddField("name").WithAlias("second"));

        query.ToString().Should().Be("""
            query Q{
                viewer{
                    first:profile{
                        id
                    }
                    second:profile{
                        name
                    }
                }
            }
            """);
    }

    [Fact]
    public void WithAlias_OnRetainedMutationBuilder_RefreshesPathsAndKeepsOrder()
    {
        FieldBuilder? retained = null;
        var mutation = QueryBuilder.CreateMutationBuilder("M")
            .AddField("archivePost", f => retained = f.AddField("author.id"))
            .AddField("publishPost");
        mutation.GetPathTo("M", "id").Should().Equal("archivePost", "author");

        retained!.WithAlias("archived").AddField("status");

        mutation.GetPathTo("M", "id").Should().Equal("archived", "author");
        mutation.Definition.Fields.Keys.Should().Equal("archivePost", "publishPost");
        mutation.Definition.Fields["archived"].Alias.Should().Be("archived");
        mutation.ToString().Should().Match("*archived:archivePost*author*id*status*publishPost*");
    }

    [Fact]
    public void WithAlias_ConflictingMutationKey_DoesNotOverwriteExistingWrite()
    {
        var mutation = QueryBuilder.CreateMutationBuilder("M").AddField("archivePost.id");
        var add = () => mutation.AddField("publishPost", f => f.WithAlias("archivePost").AddField("name"));

        add.Should().Throw<InvalidOperationException>();
        mutation.ToString().Should().Contain("archivePost").And.NotContain("name").And.NotContain("publishPost");
    }
}
