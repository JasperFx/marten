#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Daemon;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Parking;

/// <summary>Names its identity as text, so one event type serves every kind of identity.</summary>
public record IndexedVisit(string Key, bool Broken = false);

public record struct IndexedDeskId(int Value);
public record struct IndexedCodeId(string Value);

public class DeskVisits: Visits<IndexedDeskId>;
public class CodeVisits: Visits<IndexedCodeId>;

public class IndexedVisitsProjection<TDoc, TId>: MultiStreamProjection<TDoc, TId>
    where TDoc : Visits<TId>, new()
    where TId : notnull
{
    // Only while a test says so
    public static bool IsBroken { get; set; }

    public IndexedVisitsProjection()
    {
        Name = "Indexed" + typeof(TDoc).Name;
        Identity<IndexedVisit>(x => ParkedIdentityText.Parse<TId>(x.Key));
        Options.UseSliceIndex();
    }

    public override TDoc? Evolve(TDoc? snapshot, TId id, IEvent e)
    {
        if (e.Data is not IndexedVisit visit) return snapshot;
        if (visit.Broken && IsBroken) throw new InvalidOperationException("nobody can read this entry");

        snapshot ??= new TDoc();
        snapshot.Count++;
        return snapshot;
    }
}

/// <summary>
/// The slice index over every type of identity it takes: written by the running shard, read back to replay a parked
/// identity, and written again by a rebuild.
/// </summary>
public class slice_index_identity_types: OneOffConfigurationsContext
{
    private static readonly TimeSpan Generous = 30.Seconds();

    [Fact]
    public Task guids() => parkAndReplayAsync<GuidVisits, Guid>("uuid", Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public Task strings() => parkAndReplayAsync<TextVisits, string>("character varying", "o'hare", "O'Hare");

    [Fact]
    public Task ints() => parkAndReplayAsync<NumberVisits, int>("integer", -7, 7);

    [Fact]
    public Task longs() => parkAndReplayAsync<BigNumberVisits, long>("bigint", long.MinValue, long.MaxValue);

    [Fact]
    public Task dates() => parkAndReplayAsync<DayVisits, DateOnly>("date", new DateOnly(2026, 12, 28), DateOnly.MaxValue);

    [Fact]
    public Task strong_typed_guids() => parkAndReplayAsync<SuiteVisits, VisitSuiteId>("uuid",
        new VisitSuiteId(Guid.NewGuid()), new VisitSuiteId(Guid.NewGuid()));

    [Fact]
    public Task strong_typed_ints()
        => parkAndReplayAsync<DeskVisits, IndexedDeskId>("integer", new IndexedDeskId(1), new IndexedDeskId(2));

    [Fact]
    public Task strong_typed_strings() => parkAndReplayAsync<CodeVisits, IndexedCodeId>("character varying",
        new IndexedCodeId("A-1"), new IndexedCodeId("B-2"));

    private async Task parkAndReplayAsync<TDoc, TId>(string columnType, TId bystander, TId failing)
        where TDoc : Visits<TId>, new() where TId : notnull
    {
        StoreOptions(opts =>
        {
            opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
            opts.Projections.Add(new IndexedVisitsProjection<TDoc, TId>(), ProjectionLifecycle.Async);
            opts.Projections.SlowPollingTime = 100.Milliseconds();
            opts.Projections.FastPollingTime = 50.Milliseconds();
        });

        var token = TestContext.Current.CancellationToken;
        var database = (IEventDatabase)theStore.Storage.Database;
        var name = "Indexed" + typeof(TDoc).Name;
        var (bystanderText, failingText) = (ParkedIdentityText.Format(bystander), ParkedIdentityText.Format(failing));

        async Task visitAsync(string key, bool broken = false)
        {
            await using var session = theStore.LightweightSession();
            session.Events.StartStream(Guid.NewGuid(), new IndexedVisit(key, broken));
            await session.SaveChangesAsync(token);
        }

        async Task<int?> countAsync(TId id)
        {
            await using var query = theStore.QuerySession();
            return (await query.Query<TDoc>().ToListAsync(token)).SingleOrDefault(x => x.Id.Equals(id))?.Count;
        }

        await visitAsync(bystanderText);
        await visitAsync(failingText);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theStore.WaitForNonStaleProjectionDataAsync(Generous);
        (await countAsync(bystander)).ShouldBe(1);
        (await countAsync(failing)).ShouldBe(1);

        IndexedVisitsProjection<TDoc, TId>.IsBroken = true;
        try
        {
            await visitAsync(failingText, true);
            await visitAsync(failingText);
            await visitAsync(bystanderText);
            await theStore.WaitForNonStaleProjectionDataAsync(Generous);
        }
        finally
        {
            IndexedVisitsProjection<TDoc, TId>.IsBroken = false;
        }

        // Only the failing identity is parked, and the index has the events that came for it since
        var parked = (await database.FetchParkedIdentitiesAsync(new ParkedIdentityQuery { ProjectionName = name },
            token)).ShouldHaveSingleItem();
        parked.IdentityText.ShouldBe(failingText);
        (await countAsync(failing)).ShouldBe(1);
        (await countAsync(bystander)).ShouldBe(2);

        var indexed = new[]
        {
            (bystanderText, 1L), (failingText, 2L), (failingText, 3L), (failingText, 4L), (bystanderText, 5L)
        };
        (await indexAsync(name, columnType)).ShouldBe(indexed);

        // Its events are read back from the index, all of them and nobody else's
        var page = await ((IEventStore<IDocumentOperations, IQuerySession>)theStore).LoadIdentityEventsAsync(database,
            new IdentityEventsRequest { ProjectionName = name, Identity = failing }, token);
        page.Source.ShouldBe(IdentityEventSource.SliceIndex);
        page.Events.Select(x => x.Sequence).ShouldBe([2, 3, 4]);

        // By the projection's own identity. The parked row has the simple value inside a strong-typed one.
        (await daemon.ReplayParkedIdentityAsync(name, null, failing, token)).Outcome
            .ShouldBe(ParkedReplayOutcome.Replayed);
        (await countAsync(failing)).ShouldBe(3);
        (await database.FetchParkedIdentitiesAsync(new ParkedIdentityQuery { ProjectionName = name }, token))
            .ShouldBeEmpty();

        // A rebuild empties the index and writes it again
        await daemon.RebuildProjectionAsync(name, Generous, token);
        (await countAsync(failing)).ShouldBe(3);
        (await countAsync(bystander)).ShouldBe(2);
        (await indexAsync(name, columnType)).ShouldBe(indexed);

        await daemon.StopAllAsync();
    }

    private async Task<List<(string Identity, long Sequence)>> indexAsync(string projectionName, string columnType)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();

        var value = columnType == "date" ? "to_char(identity, 'YYYY-MM-DD')" : "identity::text";
        command.CommandText =
            $"select {value}, seq_id, pg_typeof(identity)::text from {SchemaName}.{SliceIndexTable.NameFor(projectionName, 1)} order by seq_id";

        var rows = new List<(string, long)>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            reader.GetString(2).ShouldBe(columnType);
            rows.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return rows;
    }
}
