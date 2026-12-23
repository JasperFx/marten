using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

public class Announcement
{
    public Guid Id { get; set; }
    public int Total { get; set; }
}

public class AnnouncementDetail
{
    public Guid Id { get; set; }
    public int Total { get; set; }
}

/// <summary>
///     Writes a row for every event it performs the side effects of, in the transaction that stores its progress
/// </summary>
public partial class AnnouncementProjection(string schema, uint version): SingleStreamProjection<Announcement, Guid>
{
    public override Announcement Evolve(Announcement snapshot, Guid id, IEvent e) =>
        new() { Id = id, Total = (snapshot?.Total ?? 0) + ((Counted)e.Data).Amount };

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<Announcement> slice)
    {
        side_effects_of_a_composite.Write(operations, schema, "first", version, slice.Events());
        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     The same in a later stage
/// </summary>
public partial class AnnouncementDetailProjection(string schema, uint version): SingleStreamProjection<AnnouncementDetail, Guid>
{
    public override AnnouncementDetail Evolve(AnnouncementDetail snapshot, Guid id, IEvent e) =>
        new() { Id = id, Total = (snapshot?.Total ?? 0) + ((e.Data as Counted)?.Amount ?? 0) };

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<AnnouncementDetail> slice)
    {
        side_effects_of_a_composite.Write(operations, schema, "second", version, slice.Events().Where(x => x.Data is Counted));
        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     marten#6420: the members of a composite hand over their side effects together, and every event gets those of every
///     member exactly once, however many releases there are
/// </summary>
public class side_effects_of_a_composite: IAsyncLifetime
{
    private const string Schema = "side_effects_of_a_composite";
    private readonly Guid _stream = Guid.NewGuid();
    private DocumentStore _store;
    private IProjectionDaemon _daemon;

    internal static void Write(IDocumentOperations operations, string schema, string member, uint version, IEnumerable<IEvent> events)
    {
        foreach (var e in events)
        {
            operations.QueueSqlCommand($"insert into {schema}.ledger (seq, member, version) values (?, ?, ?)", e.Sequence, member, (int)version);
        }
    }

    public async ValueTask InitializeAsync()
        => await List($"drop schema if exists {Schema} cascade; create schema {Schema}; create table {Schema}.ledger (seq bigint, member text, version int)");

    public async ValueTask DisposeAsync() => await stop();

    private async Task stop()
    {
        if (_daemon != null) await _daemon.StopAllAsync();
        _daemon?.Dispose();
        _daemon = null;
        if (_store != null) await _store.DisposeAsync();
    }

    // The one node there is gets the next release
    private async Task deploy(uint version, uint? prior)
    {
        await stop();
        _store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = Schema;
            opts.DisableNpgsqlLogging = true;
            opts.Projections.VersionComparisonTime = 100.Milliseconds();
            opts.Projections.VersionTakeoverTime = 1.Seconds();
            opts.Projections.CompositeProjectionFor("Announcements", p =>
            {
                p.Version = version;
                p.Add(new AnnouncementProjection(Schema, version));
                p.Add(new AnnouncementDetailProjection(Schema, version), 2);
                if (prior.HasValue) p.KeepPriorVersion(prior.Value);
            });
        });

        // A few events that nobody has seen when it starts. A composite that is all new goes through what is there
        // already in silence, with or without two versions.
        if (prior.HasValue) await append(3);
        _daemon = await _store.BuildProjectionDaemonAsync();
        await _daemon.StartAllAsync();
    }

    private async Task append(int events)
    {
        await using var session = _store.LightweightSession();
        session.Events.Append(_stream, Enumerable.Range(0, events).Select(object (_) => new Counted(1)).ToArray());
        await session.SaveChangesAsync();
    }

    private async Task appendForAWhile()
    {
        for (var i = 0; i < 10; i++)
        {
            await append(2);
            await Task.Delay(50.Milliseconds());
        }
    }

    private async Task until(uint version, ProjectionRolloutState state)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await _store.Advanced.ProjectionRollouts.FetchStateAsync("Announcements", version) == state) return;
            await Task.Delay(50.Milliseconds());
        }

        throw new TimeoutException($"Version {version} did not become {state}");
    }

    private static async Task<string[]> List(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var reader = await conn.CreateCommand(sql).ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync()) values.Add(reader.GetValue(0).ToString());
        return values.ToArray();
    }

    private async Task everyMemberDidEveryEventOnce()
    {
        string[] missing;
        var tries = 0;
        do
        {
            await Task.Delay(100.Milliseconds());
            missing = await List($"select seq_id || ' ' || member from {Schema}.mt_events cross join (values ('first'), ('second')) as m(member) where not exists (select 1 from {Schema}.ledger as l where l.seq = seq_id and l.member = m.member)");
        } while (missing.Length > 0 && tries++ < 200);

        missing.ShouldBeEmpty();
        await Task.Delay(500.Milliseconds());
        (await List($"select seq || ' ' || member from {Schema}.ledger group by seq, member having count(*) > 1")).ShouldBeEmpty();

        // Never one member of the one version and one of the other
        (await List($"select seq from {Schema}.ledger group by seq having count(distinct version) > 1")).ShouldBeEmpty();
    }

    private Task<string[]> lastPerformedBy() =>
        List($"select distinct version from {Schema}.ledger where seq = (select max(seq) from {Schema}.ledger)");

    private static async Task<long> handovers() =>
        long.Parse((await List($"select coalesce(max(side_effect_epoch), 0) from {Schema}.mt_event_progression")).Single());

    [Fact]
    public async Task through_three_releases_and_back()
    {
        await deploy(1, null);
        await appendForAWhile();

        for (uint version = 2; version < 4; version++)
        {
            await deploy(version, version - 1);
            await appendForAWhile();
            await until(version, ProjectionRolloutState.Promoted);
            await appendForAWhile();
            await everyMemberDidEveryEventOnce();
            (await lastPerformedBy()).ShouldBe([version.ToString()]);
        }

        // Each of the two took over once, and nobody kept going back and forth
        (await handovers()).ShouldBeLessThan(5);

        // Version 2 passed them on, and is no less done for that. Nothing has version 1 any more.
        await until(2, ProjectionRolloutState.Retired);

        // And a release back
        await deploy(2, 1);
        await appendForAWhile();
        await everyMemberDidEveryEventOnce();
        (await lastPerformedBy()).ShouldBe(["2"]);
        (await handovers()).ShouldBeLessThan(8);
    }
}
