using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>Question 2 of marten#6519: the copy has a duplicated column the live table does not have.</summary>
public class changed_columns_across_a_swap: SchemaSwapContext
{
    private readonly Guid theId = Guid.NewGuid();

    private async Task buildAsync(bool notNull = false)
    {
        foreach (var (schema, source) in new[] { (Live, "live"), (Shadow, "shadow") })
        {
            var store = StoreWithDocumentsIn(schema, opts =>
            {
                if (schema == Shadow) opts.Schema.For<SwapDoc>().Duplicate(x => x.Name, notNull: notNull);
            });
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            await using var session = store.LightweightSession();
            session.Store(new SwapDoc { Id = theId, Source = source, Name = "Swap", Number = 1 });
            await session.SaveChangesAsync();
        }
    }

    private DocumentStore newCode(bool notNull = false) =>
        SingleConnectionStore(opts => opts.Schema.For<SwapDoc>().Duplicate(x => x.Name, notNull: notNull));

    [Fact]
    public async Task martens_own_queries_name_their_columns_and_keep_working()
    {
        await buildAsync();
        var store = SingleConnectionStore();

        async Task<string[]> read()
        {
            await using var session = store.QuerySession();
            return
            [
                (await session.LoadAsync<SwapDoc>(theId)).Source,
                (await session.Query<SwapDoc>().Where(x => x.Name == "Swap").SingleAsync()).Source,
                (await session.QueryAsync(new SwapDocById { Id = theId })).Source
            ];
        }

        for (var i = 0; i < 4; i++) (await read()).Distinct().ShouldBe(["live"]);
        await SwapAsync();
        (await read()).Distinct().ShouldBe(["shadow"]);
    }

    [Fact]
    public async Task a_prepared_select_star_fails_once_and_npgsql_then_prepares_it_again()
    {
        await buildAsync();
        await using var conn = await OpenAsync(SingleConnection(autoPrepare: true));
        var sql = $"select * from {Live}.{DocTable}";
        for (var i = 0; i < 3; i++) await ExecuteAsync(conn, sql);

        await SwapAsync();

        var ex = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(conn, sql));
        ex.SqlState.ShouldBe("0A000");
        ex.MessageText.ShouldBe("cached plan must not change result type");

        await ExecuteAsync(conn, sql);
    }

    [Fact]
    public async Task an_unprepared_select_star_does_not_fail()
    {
        await buildAsync();
        await using var conn = await OpenAsync(SingleConnection(autoPrepare: false));
        var sql = $"select * from {Live}.{DocTable}";
        for (var i = 0; i < 3; i++) await ExecuteAsync(conn, sql);

        await SwapAsync();

        await ExecuteAsync(conn, sql);
    }

    [Fact]
    public async Task in_an_open_transaction_the_failure_ends_the_transaction()
    {
        await buildAsync();
        await using var conn = await OpenAsync(SingleConnection(autoPrepare: true));
        var sql = $"select * from {Live}.{DocTable}";
        for (var i = 0; i < 3; i++) await ExecuteAsync(conn, sql);

        await using var tx = await conn.BeginTransactionAsync();
        await SwapAsync();

        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(conn, sql, tx))).SqlState.ShouldBe("0A000");
        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(conn, sql, tx))).SqlState.ShouldBe("25P02");
    }

    [Fact]
    public async Task martens_read_retry_hides_the_failure_outside_a_transaction()
    {
        await buildAsync();
        var store = SingleConnectionStore();

        async Task<int> columns()
        {
            await using var session = store.QuerySession();
            await using var reader =
                await session.ExecuteReaderAsync(new NpgsqlCommand($"select * from {Live}.{DocTable}"));
            return reader.FieldCount;
        }

        var before = 0;
        for (var i = 0; i < 3; i++) before = await columns();

        await SwapAsync();

        (await columns()).ShouldBe(before + 1);
    }

    [Fact]
    public async Task a_prepared_select_of_a_column_whose_type_changed_fails_the_same_way()
    {
        await buildAsync();
        await ExecuteAsync($"alter table {Live}.{DocTable} add column extra integer; alter table {Shadow}.{DocTable} add column extra bigint");
        await using var conn = await OpenAsync(SingleConnection(autoPrepare: true));
        var sql = $"select extra from {Live}.{DocTable}";
        for (var i = 0; i < 3; i++) await ExecuteAsync(conn, sql);

        await SwapAsync();

        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(conn, sql))).SqlState.ShouldBe("0A000");
    }

    [Fact]
    public async Task before_the_swap_new_code_cannot_query_the_column_only_the_copy_has()
    {
        await buildAsync();

        await using var session = newCode().QuerySession();
        var ex = await Should.ThrowAsync<Exception>(() =>
            session.Query<SwapDoc>().Where(x => x.Name == "Swap").ToListAsync());

        findPostgresException(ex).SqlState.ShouldBe(PostgresErrorCodes.UndefinedColumn);
    }

    [Fact]
    public async Task after_the_swap_old_code_writes_documents_with_a_stale_or_empty_duplicated_column()
    {
        await buildAsync();
        await SwapAsync();

        var added = Guid.NewGuid();
        await using (var old = SingleConnectionStore().LightweightSession())
        {
            old.Store(new SwapDoc { Id = theId, Name = "Renamed by old code" }, new SwapDoc { Id = added, Name = "Added by old code" });
            await old.SaveChangesAsync();
        }

        (await ScalarAsync<string>($"select name from {Live}.{DocTable} where id = '{theId}'")).ShouldBe("Swap");
        (await ScalarAsync<string>($"select name from {Live}.{DocTable} where id = '{added}'")).ShouldBeNull();

        // So the new code's LINQ query answers wrongly, with no error
        await using var session = newCode().QuerySession();
        (await session.Query<SwapDoc>().Where(x => x.Name == "Added by old code").CountAsync()).ShouldBe(0);
        (await session.Query<SwapDoc>().Where(x => x.Name == "Swap").SingleAsync()).Name.ShouldBe("Renamed by old code");
    }

    [Fact]
    public async Task after_the_swap_old_code_cannot_insert_when_the_new_column_is_not_null()
    {
        await buildAsync(notNull: true);
        await SwapAsync();

        await using var old = SingleConnectionStore().LightweightSession();
        old.Store(new SwapDoc { Id = Guid.NewGuid(), Name = "Added by old code" });
        var ex = await Should.ThrowAsync<Exception>(() => old.SaveChangesAsync());

        findPostgresException(ex).SqlState.ShouldBe(PostgresErrorCodes.NotNullViolation);
    }

    private static PostgresException findPostgresException(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is PostgresException pg) return pg;
        }

        throw new InvalidOperationException("No PostgresException", ex);
    }
}
