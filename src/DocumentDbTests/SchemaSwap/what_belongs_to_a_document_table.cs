using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Events.Projections.Flattened;
using Marten.Patching;
using Marten.Schema;
using Marten.Services;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

public class SwapOwner
{
    public Guid Id { get; set; }
}

public class SwapChild: RichSwapDoc
{
}

public class RichSwapDoc
{
    public Guid Id { get; set; }
    public string Source { get; set; }
    public string Name { get; set; }
    public string Code { get; set; }
    public int Number { get; set; }
    public Guid? OwnerId { get; set; }
    public DateTime Due { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
}

public class NumberedSwapDoc
{
    public int Id { get; set; }
    public string Source { get; set; }
}

public record SwapKey(string Value);

public record KeyedStarted(SwapKey Key);

public class KeyedAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public SwapKey Key { get; set; }

    [NaturalKeySource]
    public void Apply(KeyedStarted e) => Key = e.Key;
}

public record FlatStarted(string Name);

public class FlatSwapProjection: FlatTableProjection
{
    public FlatSwapProjection(): base("swap_flat", SchemaNameSource.EventSchema)
    {
        Table.AddColumn<Guid>("id").AsPrimaryKey();
        Project<FlatStarted>(map => map.Map(x => x.Name));
    }
}

/// <summary>Question 4 of marten#6519: what moves with a document table, what has to be moved, and what keeps the old table.</summary>
public class what_belongs_to_a_document_table: SchemaSwapContext
{
    private const string RichTable = "mt_doc_richswapdoc";

    private static void configure(StoreOptions opts)
    {
        opts.Schema.For<RichSwapDoc>()
            .AddSubClass<SwapChild>()
            .Duplicate(x => x.Name)
            .Index(x => x.Due)
            .Index(x => x.Number)
            .UniqueIndex(UniqueIndexType.Computed, x => x.Code)
            .FullTextIndex(x => x.Name)
            .GinIndexJsonData()
            .ForeignKey<SwapOwner>(x => x.OwnerId)
            .SoftDeletedWithIndex()
            .UseOptimisticConcurrency(true)
            .FillFactor(80)
            .MultiTenanted()
            .UseRowLevelSecurity();
    }

    private DocumentStore richStore(string schema) => SeparateStore(opts =>
    {
        opts.AutoCreateSchemaObjects = AutoCreate.All;
        configure(opts);
        opts.Schema.For<RichSwapDoc>().DatabaseSchemaName(schema);
    });

    private async Task<(DocumentStore Live, Guid Id)> buildAsync()
    {
        var id = Guid.NewGuid();
        var live = richStore(Live);
        foreach (var (store, source) in new[] { (live, "live"), (richStore(Shadow), "shadow") })
        {
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            await using var session = store.LightweightSession("red");
            session.Store(new RichSwapDoc { Id = id, Source = source, Name = "Swap", Code = "ABC" });
            await session.SaveChangesAsync();
        }

        return (live, id);
    }

    // Everything PostgreSQL attaches to a table: what kind it is, its name, and its definition with the schemas taken out
    private Task<List<string>> attachedTo(string schema, string table) => ListAsync(
        $"""
         select replace(replace(x, '{schema}.', ''), '{Live}.', '') from (
           select 'index ' || pg_get_indexdef(indexrelid) as x from pg_index where indrelid = '{schema}.{table}'::regclass
           union all select 'constraint ' || conname || ' ' || pg_get_constraintdef(oid) from pg_constraint where conrelid = '{schema}.{table}'::regclass
           union all select 'policy ' || polname || ' ' || pg_get_expr(polqual, polrelid) from pg_policy where polrelid = '{schema}.{table}'::regclass
           union all select 'rls ' || relrowsecurity || ' ' || relforcerowsecurity from pg_class where oid = '{schema}.{table}'::regclass
           union all select 'options ' || reloptions::text from pg_class where oid = '{schema}.{table}'::regclass
         ) t order by 1
         """);

    [Fact]
    public async Task indexes_constraints_policies_and_storage_options_move_with_the_table()
    {
        var (_, _) = await buildAsync();
        var before = await attachedTo(Live, RichTable);
        foreach (var kind in new[] { "index ", "constraint ", "policy ", "rls true true", "options " })
        {
            before.ShouldContain(x => x.StartsWith(kind));
        }

        await SwapAsync(RichTable);

        (await attachedTo(Live, RichTable)).ShouldBe(before);
        (await attachedTo(Retired, RichTable)).ShouldBe(before);
        await richStore(Live).Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    /// <summary>
    ///     Not wanted, only how it is: <c>NgramIndex</c> takes the schema of <c>mt_grams_vector</c> from the document, where
    ///     every other index expression and the LINQ query take it from the store. So a document with an ngram index cannot
    ///     get a table in a schema of its own, shadow schema or not. Turn this around when that is fixed.
    /// </summary>
    [Fact]
    public async Task an_ngram_index_looks_for_its_function_in_the_schema_of_the_document()
    {
        var store = StoreWithDocumentsIn(Shadow, opts => opts.Schema.For<SwapDoc>().NgramIndex(x => x.Name));

        var ex = await Should.ThrowAsync<Exception>(() => store.Storage.ApplyAllConfiguredChangesToDatabaseAsync());

        var inner = (ex as PostgresException ?? ex.InnerException as PostgresException).ShouldNotBeNull();
        inner.SqlState.ShouldBe(PostgresErrorCodes.UndefinedFunction);
        inner.MessageText.ShouldContain($"{Shadow}.mt_grams_vector");
    }

    [Fact]
    public async Task marten_creates_no_function_that_names_a_document_table()
    {
        await buildAsync();

        (await ListAsync(
                $"select p.proname::text from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname in ('{Live}', '{Shadow}') and p.prosrc like '%mt_doc_%'"))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task shadow_and_retired_schemas_are_not_drift()
    {
        await buildAsync();
        await richStore(Live).Storage.Database.AssertDatabaseMatchesConfigurationAsync();
        await SwapAsync(RichTable);
        await richStore(Live).Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task every_kind_of_marten_write_after_the_swap_lands_in_the_new_table()
    {
        var id = await BuildLiveAndShadowAsync();
        var store = StoreWithDocumentsIn(Live);
        await using (var warmup = store.LightweightSession())
        {
            warmup.Store(new SwapDoc { Id = Guid.NewGuid(), Source = "live" });
            await warmup.SaveChangesAsync();
        }

        await SwapAsync();
        var retired = await ListAsync($"select id::text || ' ' || xmin::text || ' ' || data::text from {Retired}.{DocTable} order by 1");
        retired.Count.ShouldBe(2);

        async Task<string> write(Action<IDocumentSession> action)
        {
            await using var session = store.LightweightSession();
            action(session);
            await session.SaveChangesAsync();
            return await ScalarAsync<string>($"select data ->> 'Source' from {Live}.{DocTable} where id = '{id}'");
        }

        (await write(s => s.Store(new SwapDoc { Id = id, Source = "store" }))).ShouldBe("store");
        (await write(s => s.Update(new SwapDoc { Id = id, Source = "update" }))).ShouldBe("update");
        (await write(s => s.Patch<SwapDoc>(id).Set(x => x.Source, "patch"))).ShouldBe("patch");
        (await write(s => s.Delete<SwapDoc>(id))).ShouldBeNull();
        (await write(s => s.Insert(new SwapDoc { Id = id, Source = "insert" }))).ShouldBe("insert");
        (await write(s => s.DeleteWhere<SwapDoc>(x => x.Source == "insert"))).ShouldBeNull();

        await store.BulkInsertAsync(new[] { new SwapDoc { Id = id, Source = "bulk" } });
        await store.BulkInsertAsync(new[] { new SwapDoc { Id = id, Source = "bulk overwrite" } }, BulkInsertMode.OverwriteExisting);
        (await write(_ => { })).ShouldBe("bulk overwrite");

        (await ListAsync($"select id::text || ' ' || xmin::text || ' ' || data::text from {Retired}.{DocTable} order by 1")).ShouldBe(retired);
    }

    [Fact]
    public async Task writes_against_every_feature_of_a_document_table_land_in_the_new_one()
    {
        var (store, id) = await buildAsync();
        await SwapAsync(RichTable);

        await using (var session = store.LightweightSession("red"))
        {
            var doc = await session.LoadAsync<RichSwapDoc>(id);
            doc.Source.ShouldBe("shadow");
            doc.Name = "Renamed";
            session.Store(doc);
            await session.SaveChangesAsync();
            session.Delete(doc);
            await session.SaveChangesAsync();
        }

        (await ScalarAsync<string>($"select name || ' ' || mt_deleted from {Live}.{RichTable}")).ShouldBe("Renamed true");
        (await ScalarAsync<string>($"select name || ' ' || mt_deleted from {Retired}.{RichTable}")).ShouldBe("Swap false");
    }

    [Fact]
    public async Task a_copy_built_by_a_whole_store_in_the_shadow_schema_points_at_shadow_functions_and_shadow_documents()
    {
        await buildAsync();
        await ExecuteAsync($"drop schema {Shadow} cascade");
        var whole = SeparateStore(opts =>
        {
            opts.DatabaseSchemaName = Shadow;
            configure(opts);
        });
        await whole.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await SwapAsync(RichTable);

        var attached = await ListAsync(
            $"select pg_get_indexdef(indexrelid) from pg_index where indrelid = '{Live}.{RichTable}'::regclass union all select pg_get_constraintdef(oid) from pg_constraint where conrelid = '{Live}.{RichTable}'::regclass");
        attached.ShouldContain(x => x.Contains($"{Shadow}.mt_immutable_timestamp"));
        attached.ShouldContain(x => x.StartsWith("FOREIGN KEY") && x.Contains($"REFERENCES {Shadow}.mt_doc_swapowner"));

        // Marten's LINQ calls the live schema's function, so that index is dead weight
        await using var conn = await OpenAsync();
        await ExecuteAsync(conn, "set enable_seqscan = off");
        async Task<string> plan(string schema) => string.Join("\n", await ListAsync(conn,
            $"explain select id from {Live}.{RichTable} where {schema}.mt_immutable_timestamp(data ->> 'Due') = '2026-01-01'"));
        (await plan(Live)).ShouldNotContain("_idx_due");
        (await plan(Shadow)).ShouldContain("_idx_due");

        // and Marten reports drift
        await Should.ThrowAsync<Exception>(() => richStore(Live).Storage.Database.AssertDatabaseMatchesConfigurationAsync());
    }

    [Fact]
    public async Task the_hilo_sequence_is_a_row_in_the_store_schema_and_is_not_touched()
    {
        void number(StoreOptions opts, string schema) => opts.Schema.For<NumberedSwapDoc>().DatabaseSchemaName(schema);
        var live = SeparateStore(opts => number(opts, Live));
        await live.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await SeparateStore(opts => number(opts, Shadow)).Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var first = new NumberedSwapDoc();
        await using (var session = live.LightweightSession())
        {
            session.Store(first);
            await session.SaveChangesAsync();
        }

        await ExecuteAsync($"insert into {Shadow}.mt_doc_numberedswapdoc select * from {Live}.mt_doc_numberedswapdoc");
        await SwapAsync("mt_doc_numberedswapdoc");

        (await ListAsync($"select n.nspname::text from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relname = 'mt_hilo' and n.nspname in ('{Live}', '{Shadow}', '{Retired}')"))
            .ShouldBe([Live]);

        // A new node takes the next block and does not collide with ids the copy holds
        var second = new NumberedSwapDoc();
        await using var next = SeparateStore(opts => number(opts, Live)).LightweightSession();
        next.Insert(second);
        await next.SaveChangesAsync();
        second.Id.ShouldBeGreaterThan(first.Id);
    }

    [Fact]
    public async Task a_flat_table_function_names_its_table_and_follows_the_name()
    {
        var store = SeparateStore(opts => opts.Projections.Add<FlatSwapProjection>(ProjectionLifecycle.Inline));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var before = Guid.NewGuid();
        await using var session = store.LightweightSession();
        session.Events.StartStream(before, new FlatStarted("before"));
        await session.SaveChangesAsync();

        // This function does name the table, in a body PostgreSQL stores as text
        (await ScalarAsync<long>(
            $"select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = '{Live}' and p.prosrc like '%{Live}.swap_flat%'"))
            .ShouldBe(1);

        await ExecuteAsync(
            $"create schema {Shadow}; create table {Shadow}.swap_flat (like {Live}.swap_flat including all); alter table {Shadow}.swap_flat rename constraint swap_flat_pkey to pkey_swap_flat_id");
        await SwapAsync("swap_flat");

        // The same session, and so the same warm function plan, writes to the new table
        session.Events.StartStream(Guid.NewGuid(), new FlatStarted("after"));
        await session.SaveChangesAsync();

        (await ListAsync($"select name::text from {Live}.swap_flat")).ShouldBe(["after"]);
        (await ListAsync($"select name::text from {Retired}.swap_flat")).ShouldBe(["before"]);
    }

    [Fact]
    public async Task create_table_like_renames_the_primary_key_and_breaks_the_flat_table_function()
    {
        var store = SeparateStore(opts => opts.Projections.Add<FlatSwapProjection>(ProjectionLifecycle.Inline));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await ExecuteAsync($"create schema {Shadow}; create table {Shadow}.swap_flat (like {Live}.swap_flat including all)");

        var named = "select conname::text from pg_constraint where contype = 'p' and conrelid = '{0}.swap_flat'::regclass";
        (await ScalarAsync<string>(string.Format(named, Live))).ShouldBe("pkey_swap_flat_id");
        (await ScalarAsync<string>(string.Format(named, Shadow))).ShouldBe("swap_flat_pkey");

        await SwapAsync("swap_flat");

        // The function says "ON CONFLICT ON CONSTRAINT pkey_swap_flat_id"
        await using var session = store.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new FlatStarted("after"));
        var ex = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        (ex as PostgresException ?? ex.InnerException as PostgresException).ShouldNotBeNull().SqlState
            .ShouldBe(PostgresErrorCodes.UndefinedObject);
    }

    [Fact]
    public async Task the_natural_key_table_belongs_to_the_event_store_and_stays()
    {
        void snapshot(StoreOptions opts, string schema)
        {
            opts.Projections.Snapshot<KeyedAggregate>(SnapshotLifecycle.Inline);
            opts.Schema.For<KeyedAggregate>().DatabaseSchemaName(schema);
        }

        var store = SeparateStore(opts => snapshot(opts, Live));
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        var id = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<KeyedAggregate>(id, new KeyedStarted(new SwapKey("K1")));
            await session.SaveChangesAsync();
        }

        await SeparateStore(opts => snapshot(opts, Shadow)).Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await ExecuteAsync($"insert into {Shadow}.mt_doc_keyedaggregate select * from {Live}.mt_doc_keyedaggregate");

        // The copy's DDL makes no second natural key table: its name comes from the event store's schema
        (await ListAsync($"select n.nspname::text from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relname = 'mt_natural_key_keyedaggregate' and n.nspname in ('{Live}', '{Shadow}')"))
            .ShouldBe([Live]);

        await SwapAsync("mt_doc_keyedaggregate");

        await using var query = store.LightweightSession();
        (await query.Events.FetchLatest<KeyedAggregate, SwapKey>(new SwapKey("K1"))).ShouldNotBeNull().Id.ShouldBe(id);
        (await query.Events.FetchForWriting<KeyedAggregate, SwapKey>(new SwapKey("K1"))).Aggregate.ShouldNotBeNull();
    }

    [Fact]
    public async Task views_and_parsed_function_bodies_and_publications_keep_the_old_table()
    {
        await BuildLiveAndShadowAsync();
        var publication = Live + "_pub";
        await ExecuteAsync(
            $"""
             drop publication if exists {publication};
             create view {Live}.report as select data ->> 'Source' as source from {Live}.{DocTable};
             create function {Live}.by_text() returns text language sql as $$ select data ->> 'Source' from {Live}.{DocTable} $$;
             create function {Live}.by_plpgsql() returns text language plpgsql as $$ begin return (select data ->> 'Source' from {Live}.{DocTable}); end $$;
             create function {Live}.by_parsed() returns text language sql return (select data ->> 'Source' from {Live}.{DocTable});
             """);

        // wal_level is irrelevant to which table the publication lists
        await ExecuteAsync($"set client_min_messages = error; create publication {publication} for table {Live}.{DocTable}");

        await using var conn = await OpenAsync();
        async Task<string> read(string from) => await ScalarAsync<string>(conn, $"select {from}");
        foreach (var function in new[] { "by_text", "by_plpgsql", "by_parsed" }) (await read($"{Live}.{function}()")).ShouldBe("live");

        await SwapAsync();

        // Stored as text, looked up by name
        (await read($"{Live}.by_text()")).ShouldBe("shadow");
        (await read($"{Live}.by_plpgsql()")).ShouldBe("shadow");

        // Stored as a reference to the table itself
        (await read($"{Live}.by_parsed()")).ShouldBe("live");
        (await read($"source from {Live}.report")).ShouldBe("live");
        (await ScalarAsync<string>($"select schemaname::text from pg_publication_tables where pubname = '{publication}'")).ShouldBe(Retired);

        await ExecuteAsync($"drop publication {publication}");
    }

    [Fact]
    public async Task grants_and_triggers_belong_to_the_table_so_the_copy_needs_its_own()
    {
        await BuildLiveAndShadowAsync();
        var role = Live + "_reader";
        await ExecuteAsync(
            $"""
             do $$ begin if exists (select from pg_roles where rolname = '{role}') then drop owned by {role}; drop role {role}; end if; end $$;
             create role {role};
             grant usage on schema {Live} to {role};
             grant select on {Live}.{DocTable} to {role};
             create function {Live}.noop() returns trigger language plpgsql as $$ begin return new; end $$;
             create trigger audit after insert on {Live}.{DocTable} for each row execute function {Live}.noop();
             """);

        await SwapAsync();

        async Task<bool> canRead(string schema) =>
            await ScalarAsync<bool>($"select has_table_privilege('{role}', '{schema}.{DocTable}', 'select')");
        (await canRead(Live)).ShouldBeFalse();
        (await canRead(Retired)).ShouldBeTrue();
        (await ScalarAsync<string>("select tgrelid::regclass::text from pg_trigger where tgname = 'audit' and tgrelid::regclass::text like '" + Live + "%'"))
            .ShouldBe($"{Retired}.{DocTable}");

        await ExecuteAsync($"drop owned by {role}; drop role {role}");
    }
}
