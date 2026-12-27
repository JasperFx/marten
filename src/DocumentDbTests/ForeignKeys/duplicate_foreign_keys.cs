using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Schema;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DocumentDbTests.ForeignKeys;

/// <summary>
/// #6449: the same foreign key declared twice used to be kept twice. The schema applied once, and every later
/// schema check failed with "An item with the same key has already been added". An identical declaration is now
/// ignored, and one that differs throws while the document mapping is configured.
/// </summary>
public class duplicate_foreign_keys: OneOffConfigurationsContext
{
    private ForeignKey[] foreignKeysFor<T>() =>
        theStore.StorageFeatures.MappingFor(typeof(T)).ForeignKeys.ToArray();

    private InvalidOperationException configurationFailure(Action<StoreOptions> configure)
    {
        return Should.Throw<InvalidOperationException>(() =>
        {
            StoreOptions(configure);
            theStore.StorageFeatures.MappingFor(typeof(FkPost));
        });
    }

    private async Task assertSchemaAppliesAndMatches()
    {
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // Both of these used to throw an ArgumentException
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    [Fact]
    public async Task the_same_foreign_key_twice_is_declared_once()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<FkPost>().ForeignKey<FkAuthor>(x => x.AuthorId);

            // e.g. in another module's configuration
            opts.Schema.For<FkPost>().ForeignKey<FkAuthor>(x => x.AuthorId);
        });

        foreignKeysFor<FkPost>().Single().Name.ShouldBe("mt_doc_fkpost_author_id_fkey");

        await assertSchemaAppliesAndMatches();
    }

    [Fact]
    public async Task the_same_settings_twice_are_declared_once()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<FkPost>()
                .ForeignKey<FkAuthor>(x => x.AuthorId, fk => fk.DeleteAction = CascadeAction.Cascade);
            opts.Schema.For<FkPost>()
                .ForeignKey<FkAuthor>(x => x.AuthorId, fk => fk.DeleteAction = CascadeAction.Cascade);
        });

        foreignKeysFor<FkPost>().Single().DeleteAction.ShouldBe(CascadeAction.Cascade);

        await assertSchemaAppliesAndMatches();
    }

    [Fact]
    public async Task an_attribute_and_the_same_foreign_key_in_the_registry_is_declared_once()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<FkAttributedPost>().ForeignKey<FkAuthor>(x => x.AuthorId);
        });

        foreignKeysFor<FkAttributedPost>().Length.ShouldBe(1);

        await assertSchemaAppliesAndMatches();
    }

    [Fact]
    public void the_same_foreign_key_to_an_external_table_twice_is_declared_once()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<FkPost>().ForeignKey(x => x.AuthorId, "crm", "people", "id");
            opts.Schema.For<FkPost>().ForeignKey(x => x.AuthorId, "crm", "people", "id");
        });

        foreignKeysFor<FkPost>().Length.ShouldBe(1);
    }

    [Fact]
    public void a_different_cascade_action_throws()
    {
        var ex = configurationFailure(opts =>
        {
            opts.Schema.For<FkPost>().ForeignKey<FkAuthor>(x => x.AuthorId);
            opts.Schema.For<FkPost>()
                .ForeignKey<FkAuthor>(x => x.AuthorId, fk => fk.DeleteAction = CascadeAction.Cascade);
        });

        ex.Message.ShouldContain(typeof(FkPost).FullName!);
        ex.Message.ShouldContain("mt_doc_fkpost_author_id_fkey");
        ex.Message.ShouldContain("on delete NoAction");
        ex.Message.ShouldContain("on delete Cascade");
        ex.Message.ShouldContain("x.Name");
    }

    [Fact]
    public void a_different_referenced_document_throws()
    {
        var ex = configurationFailure(opts =>
        {
            opts.Schema.For<FkPost>().ForeignKey<FkAuthor>(x => x.AuthorId);
            opts.Schema.For<FkPost>().ForeignKey<FkEditor>(x => x.AuthorId);
        });

        ex.Message.ShouldContain("mt_doc_fkauthor");
        ex.Message.ShouldContain("mt_doc_fkeditor");
    }

    [Fact]
    public async Task a_second_foreign_key_with_its_own_name_is_kept()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<FkPost>().ForeignKey<FkAuthor>(x => x.AuthorId);
            opts.Schema.For<FkPost>().ForeignKey<FkEditor>(x => x.AuthorId, fk => fk.Name = "post_editor_fkey");
        });

        foreignKeysFor<FkPost>().Select(x => x.Name)
            .ShouldBe(["mt_doc_fkpost_author_id_fkey", "post_editor_fkey"], ignoreOrder: true);

        await assertSchemaAppliesAndMatches();
    }
}

public class FkAuthor
{
    public Guid Id { get; set; }
}

public class FkEditor
{
    public Guid Id { get; set; }
}

public class FkPost
{
    public Guid Id { get; set; }
    public Guid AuthorId { get; set; }
}

public class FkAttributedPost
{
    public Guid Id { get; set; }

    [ForeignKey(typeof(FkAuthor))]
    public Guid AuthorId { get; set; }
}
