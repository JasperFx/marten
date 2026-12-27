using System;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections.Flattened;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Projections.Flattened
{
    /// <summary>
    ///     #6468 and #6466: flat table projections.
    ///     <list type="bullet">
    ///         <item>two event types with the same simple name built one <c>mt_upsert_*</c> function between them;</item>
    ///         <item>a table name with upper-case letters failed every save (unquoted constraint and table names);</item>
    ///         <item>under <c>AutoCreate.None</c> the handlers' SQL was never compiled, so every save failed;</item>
    ///         <item><c>SetValue</c> with a quote in the text generated a function that did not compile (#6466);</item>
    ///         <item>a primary key from a nested member of the event threw when the store built the projection (#6466).</item>
    ///     </list>
    /// </summary>
    public class Bug_6468_6466_flat_table_projections: OneOffConfigurationsContext
    {
        [Fact]
        public void two_event_types_with_one_simple_name_are_refused()
        {
            var ex = Should.Throw<InvalidProjectionException>(() =>
            {
                var projection = new FlatTableProjection("flat_same", SchemaNameSource.DocumentSchema);
                projection.Table.AddColumn<Guid>("id").AsPrimaryKey();
                projection.Project<Bug6468.First.FlatSame>(map =>
                {
                    map.Map(x => x.Number);
                    map.SetValue("came", "first");
                });
                projection.Project<Bug6468.Second.FlatSame>(map =>
                {
                    map.Map(x => x.Number);
                    map.SetValue("came", "second");
                });

                projection.AssembleAndAssertValidity();
            });

            ex.Message.ShouldContain(typeof(Bug6468.First.FlatSame).FullName!);
            ex.Message.ShouldContain(typeof(Bug6468.Second.FlatSame).FullName!);
        }

        [Fact]
        public async Task a_table_name_with_upper_case_letters_upserts_and_counts()
        {
            StoreOptions(opts => opts.Projections.Add(new Bug6468UpperCaseProjection(), ProjectionLifecycle.Inline));
            await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            var id = Guid.NewGuid();
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(id, new Bug6468NoteOpened("hello", 3));
                await session.SaveChangesAsync();
            }

            await using (var session = theStore.LightweightSession())
            {
                session.Events.Append(id, new Bug6468NoteCounted());
                await session.SaveChangesAsync();
            }

            var (title, counter) = await readNote(theStore, "\"FlatNotes\"", id);
            title.ShouldBe("hello");
            counter.ShouldBe(2);
        }

        [Fact]
        public async Task with_AutoCreate_None_the_handlers_are_compiled_when_the_store_is_built()
        {
            // The schema comes from a separate migration, as in production
            StoreOptions(opts => opts.Projections.Add(new Bug6468NotesProjection(), ProjectionLifecycle.Inline));
            await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            var production = SeparateStore(opts =>
            {
                opts.AutoCreateSchemaObjects = AutoCreate.None;
                opts.Projections.Add(new Bug6468NotesProjection(), ProjectionLifecycle.Inline);
            });

            var id = Guid.NewGuid();
            await using (var session = production.LightweightSession())
            {
                session.Events.StartStream(id, new Bug6468NoteOpened("prod", 1));
                await session.SaveChangesAsync();
            }

            var (title, _) = await readNote(production, "flat_notes", id);
            title.ShouldBe("prod");

            await using (var session = production.LightweightSession())
            {
                session.Events.Append(id, new Bug6468NoteDeleted());
                await session.SaveChangesAsync();
            }

            await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand($"select count(*) from {SchemaName}.flat_notes where id = :id");
            cmd.AddNamedParameter("id", id);
            ((long)(await cmd.ExecuteScalarAsync())!).ShouldBe(0);
        }

        [Fact]
        public async Task set_value_with_a_quote_in_the_text()
        {
            StoreOptions(opts => opts.Projections.Add(new Bug6466QuoteProjection(), ProjectionLifecycle.Inline));
            await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            var id = Guid.NewGuid();
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(id, new Bug6468NoteOpened("quoted", 1));
                await session.SaveChangesAsync();
            }

            await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand($"select status from {SchemaName}.flat_quotes where id = :id");
            cmd.AddNamedParameter("id", id);
            ((string)(await cmd.ExecuteScalarAsync())!).ShouldBe("it's new");
        }

        [Fact]
        public async Task a_primary_key_from_a_nested_member_of_the_event()
        {
            StoreOptions(opts => opts.Projections.Add(new Bug6466NestedKeyProjection(), ProjectionLifecycle.Inline));
            await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            var customerId = Guid.NewGuid();
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(Guid.NewGuid(), new Bug6466Placed(new Bug6466Customer(customerId, "ann"), 7));
                await session.SaveChangesAsync();
            }

            await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand($"select amount from {SchemaName}.flat_placed where id = :id");
            cmd.AddNamedParameter("id", customerId);
            ((int)(await cmd.ExecuteScalarAsync())!).ShouldBe(7);
        }

        private async Task<(string title, int counter)> readNote(IDocumentStore store, string table, Guid id)
        {
            await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand($"select title, counter from {SchemaName}.{table} where id = :id");
            cmd.AddNamedParameter("id", id);
            await using var reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue("no row was written");
            return (reader.GetString(0), reader.GetInt32(1));
        }
    }

    public record Bug6468NoteOpened(string Title, int Size);

    public record Bug6468NoteCounted;

    public record Bug6468NoteDeleted;

    public class Bug6468UpperCaseProjection: FlatTableProjection
    {
        public Bug6468UpperCaseProjection(): base("FlatNotes", SchemaNameSource.DocumentSchema)
        {
            Table.AddColumn<Guid>("id").AsPrimaryKey();

            Project<Bug6468NoteOpened>(map =>
            {
                map.Map(x => x.Title);
                map.Map(x => x.Size);
                map.Increment("counter");
            });

            Project<Bug6468NoteCounted>(map => map.Increment("counter"));
        }
    }

    public class Bug6468NotesProjection: FlatTableProjection
    {
        public Bug6468NotesProjection(): base("flat_notes", SchemaNameSource.DocumentSchema)
        {
            Table.AddColumn<Guid>("id").AsPrimaryKey();

            Project<Bug6468NoteOpened>(map =>
            {
                map.Map(x => x.Title);
                map.Map(x => x.Size);
                map.Increment("counter");
            });

            Delete<Bug6468NoteDeleted>();
        }
    }

    public class Bug6466QuoteProjection: FlatTableProjection
    {
        public Bug6466QuoteProjection(): base("flat_quotes", SchemaNameSource.DocumentSchema)
        {
            Table.AddColumn<Guid>("id").AsPrimaryKey();

            Project<Bug6468NoteOpened>(map =>
            {
                map.Map(x => x.Title);
                map.SetValue("status", "it's new");
            });
        }
    }

    public record Bug6466Customer(Guid Id, string Name);

    public record Bug6466Placed(Bug6466Customer Customer, int Amount);

    public class Bug6466NestedKeyProjection: FlatTableProjection
    {
        public Bug6466NestedKeyProjection(): base("flat_placed", SchemaNameSource.DocumentSchema)
        {
            Table.AddColumn<Guid>("id").AsPrimaryKey();

            Project<Bug6466Placed>(map => map.Map(x => x.Amount), x => x.Customer.Id);
        }
    }
}

namespace EventSourcingTests.Projections.Flattened.Bug6468.First
{
    public record FlatSame(int Number);
}

namespace EventSourcingTests.Projections.Flattened.Bug6468.Second
{
    public record FlatSame(int Number);
}
