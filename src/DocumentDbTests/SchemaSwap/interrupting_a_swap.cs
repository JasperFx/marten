using System;
using System.Threading.Tasks;
using Marten;
using Npgsql;
using Shouldly;
using Xunit;

namespace DocumentDbTests.SchemaSwap;

/// <summary>Question 9 of marten#6519: a swap that stops halfway, and the way back after one that did not.</summary>
public class interrupting_a_swap: SchemaSwapContext
{
    private Task<string> sourceIn(string schema) => ScalarAsync<string>($"select data ->> 'Source' from {schema}.{DocTable}");

    [Fact]
    public async Task killing_the_connection_before_commit_leaves_everything_as_it_was()
    {
        var id = await BuildLiveAndShadowAsync();
        await ExecuteAsync($"create table {Live}.progress (name text primary key, seq bigint); insert into {Live}.progress values ('SwapDoc:All', 100)");
        var live = await OidOfAsync($"{Live}.{DocTable}");
        var shadow = await OidOfAsync($"{Shadow}.{DocTable}");
        var store = StoreWithDocumentsIn(Live);
        await using (var warmup = store.QuerySession()) await warmup.LoadAsync<SwapDoc>(id);

        await using (var swap = await BeginSwapAsync())
        {
            await ExecuteAsync(swap.Connection, $"update {Live}.progress set seq = 90", swap.Transaction);

            await using var session = store.QuerySession();
            var waiting = session.LoadAsync<SwapDoc>(id);
            await WaitUntilBlockedByAsync(swap.Pid);

            (await ScalarAsync<bool>($"select pg_terminate_backend({swap.Pid})")).ShouldBeTrue();

            // The reader that was waiting reads the old table
            (await waiting).Source.ShouldBe("live");
        }

        (await OidOfAsync($"{Live}.{DocTable}")).ShouldBe(live);
        (await OidOfAsync($"{Shadow}.{DocTable}")).ShouldBe(shadow);
        (await OidOfAsync($"{Retired}.{DocTable}")).ShouldBe(0u);
        (await ScalarAsync<long>($"select seq from {Live}.progress")).ShouldBe(100);
        (await sourceIn(Live)).ShouldBe("live");
        (await sourceIn(Shadow)).ShouldBe("shadow");

        // Nothing is left in the way of the next attempt
        await SwapAsync();
        (await sourceIn(Live)).ShouldBe("shadow");
    }

    [Fact]
    public async Task a_retired_table_from_an_earlier_swap_stops_the_next_one()
    {
        await BuildLiveAndShadowAsync();
        await ExecuteAsync($"create table {Retired}.{DocTable} (id uuid)");

        (await Should.ThrowAsync<PostgresException>(() => SwapAsync())).SqlState.ShouldBe(PostgresErrorCodes.DuplicateTable);

        (await sourceIn(Live)).ShouldBe("live");
    }

    [Fact]
    public async Task the_retired_table_can_be_swapped_back()
    {
        await BuildLiveAndShadowAsync();
        await SwapAsync();
        (await sourceIn(Live)).ShouldBe("shadow");

        await ExecuteAsync(
            $"begin; alter table {Live}.{DocTable} set schema {Shadow}; alter table {Retired}.{DocTable} set schema {Live}; commit;");

        (await sourceIn(Live)).ShouldBe("live");
        (await sourceIn(Shadow)).ShouldBe("shadow");
        await StoreWithDocumentsIn(Live).Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }
}
