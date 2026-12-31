using System;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public class SwapDocNote
{
    public Guid Id { get; set; }
    public Guid SwapDocId { get; set; }
}

/// <summary>Question 5 of marten#6519: another table has a foreign key to the table that is swapped.</summary>
public class foreign_keys_across_a_swap: SchemaSwapContext
{
    private const string NoteTable = "mt_doc_swapdocnote";
    private const string ForeignKeyName = "mt_doc_swapdocnote_swap_doc_id_fkey";

    private DocumentStore storeWithNotes() => StoreWithDocumentsIn(Live,
        opts => opts.Schema.For<SwapDocNote>().ForeignKey<SwapDoc>(x => x.SwapDocId));

    private async Task<(DocumentStore Store, Guid Id)> buildAsync()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = storeWithNotes();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await addNoteAsync(store, id);
        return (store, id);
    }

    private static async Task addNoteAsync(DocumentStore store, Guid docId)
    {
        await using var session = store.LightweightSession();
        session.Store(new SwapDocNote { Id = Guid.NewGuid(), SwapDocId = docId });
        await session.SaveChangesAsync();
    }

    private Task<string> definitionAsync() => ScalarAsync<string>(
        $"select pg_get_constraintdef(oid) from pg_constraint where conname = '{ForeignKeyName}' and conrelid = '{Live}.{NoteTable}'::regclass");

    [Fact]
    public async Task the_constraint_follows_the_old_table()
    {
        var (store, id) = await buildAsync();
        (await definitionAsync()).ShouldBe($"FOREIGN KEY (swap_doc_id) REFERENCES {Live}.{DocTable}(id)");

        await SwapAsync();
        (await definitionAsync()).ShouldBe($"FOREIGN KEY (swap_doc_id) REFERENCES {Retired}.{DocTable}(id)");

        // A document written after the swap cannot be referenced
        var added = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Store(new SwapDoc { Id = added });
            await session.SaveChangesAsync();
        }

        var ex = await Should.ThrowAsync<Exception>(() => addNoteAsync(store, added));
        (ex as PostgresException ?? ex.InnerException as PostgresException).ShouldNotBeNull().SqlState
            .ShouldBe(PostgresErrorCodes.ForeignKeyViolation);

        // and a referenced document can be deleted
        await using (var session = store.LightweightSession())
        {
            session.HardDelete<SwapDoc>(id);
            await session.SaveChangesAsync();
        }

        (await ScalarAsync<long>($"select count(*) from {Live}.{NoteTable} where swap_doc_id = '{id}'")).ShouldBe(1);

        // Marten sees it as drift, and the retired table cannot be dropped without CASCADE
        await Should.ThrowAsync<Exception>(() => storeWithNotes().Storage.Database.AssertDatabaseMatchesConfigurationAsync());
        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync($"drop table {Retired}.{DocTable}"))).SqlState
            .ShouldBe(PostgresErrorCodes.DependentObjectsStillExist);
    }

    [Fact]
    public async Task the_constraint_can_be_made_again_inside_the_swap_and_validated_afterwards()
    {
        var (store, _) = await buildAsync();

        await using (var swap = await BeginSwapAsync())
        {
            await ExecuteAsync(swap.Connection,
                $"alter table {Live}.{NoteTable} drop constraint {ForeignKeyName}, add constraint {ForeignKeyName} foreign key (swap_doc_id) references {Live}.{DocTable} (id) not valid",
                swap.Transaction);
            await swap.Transaction.CommitAsync();
        }

        await ExecuteAsync($"alter table {Live}.{NoteTable} validate constraint {ForeignKeyName}");
        (await definitionAsync()).ShouldBe($"FOREIGN KEY (swap_doc_id) REFERENCES {Live}.{DocTable}(id)");

        var added = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Store(new SwapDoc { Id = added });
            await session.SaveChangesAsync();
        }

        await addNoteAsync(store, added);
        await storeWithNotes().Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }
}
