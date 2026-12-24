using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;
using Weasel.Postgresql;

namespace DaemonTests.KeepPriorVersion;

public record Counted(int Amount);

public record Labelled(string Label);

public class Tally
{
    public Guid Id { get; set; }
    public int Total { get; set; }
    public string Label { get; set; }
    public string WrittenBy { get; set; }
}

/// <summary>
///     Writes which release wrote a document, so that a test can see which version it reads
/// </summary>
public partial class TallyProjection: SingleStreamProjection<Tally, Guid>
{
    private readonly string _release;

    public TallyProjection(string release)
    {
        _release = release;
        Name = "Tally";
    }

    public TallyProjection Keeping(uint version)
    {
        KeepPriorVersion(version);
        return this;
    }

    public TallyProjection KeepingWhicheverIsServed()
    {
        KeepPriorVersion();
        return this;
    }

    public override Tally Evolve(Tally snapshot, Guid id, IEvent e)
    {
        snapshot ??= new Tally { Id = id };
        switch (e.Data)
        {
            case Counted counted:
                snapshot.Total += counted.Amount;
                break;
            case Labelled labelled:
                snapshot.Label = labelled.Label;
                break;
        }

        snapshot.WrittenBy = _release;
        return snapshot;
    }
}

/// <summary>
///     marten#6420: release 1 serves version 1 of a projection, and release 2 moves to version 2 while it keeps version 1
/// </summary>
public abstract class KeepPriorVersionContext: OneOffConfigurationsContext
{
    protected void Release1(Action<StoreOptions> configure = null)
    {
        StoreOptions(opts =>
        {
            opts.Projections.Add(new TallyProjection("release 1"), ProjectionLifecycle.Async);
            configure?.Invoke(opts);
        });
    }

    protected void Release2(Action<StoreOptions> configure = null)
    {
        NextRelease(opts =>
        {
            opts.Projections.Add(new TallyProjection("release 2") { Version = 2 }.Keeping(1),
                ProjectionLifecycle.Async);
            configure?.Invoke(opts);
        });
    }

    /// <summary>
    ///     Another store on the same database
    /// </summary>
    protected void NextRelease(Action<StoreOptions> configure) => StoreOptions(configure, cleanAll: false);

    protected async Task Append(Guid stream, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(stream, events);
        await session.SaveChangesAsync();
    }

    protected async Task CatchUp()
    {
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.CatchUpAsync(CancellationToken.None);
    }

    /// <summary>
    ///     A daemon that runs reports how far it is a moment later
    /// </summary>
    protected static Task UntilReady(IDocumentStore store, string projection, uint version) =>
        Until(store, projection, version, ProjectionRolloutState.CaughtUp, ProjectionRolloutState.Promoted,
            ProjectionRolloutState.Retired);

    protected static async Task Until(IDocumentStore store, string projection, uint version,
        params ProjectionRolloutState[] states)
    {
        ProjectionRolloutState? state = null;
        for (var i = 0; i < 400; i++)
        {
            state = await store.Advanced.ProjectionRollouts.FetchStateAsync(projection, version);
            if (state.HasValue && states.Contains(state.Value)) return;
            await Task.Delay(50);
        }

        throw new TimeoutException($"Version {version} of {projection} is still {state}");
    }

    protected static SessionOptions Reading(params ProjectionVersionSelector[] versions)
    {
        var options = new SessionOptions { Tracking = DocumentTracking.None };
        foreach (var version in versions) options.ProjectionVersions.Add(version);
        return options;
    }

    protected async Task<object> Scalar(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var command = conn.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    protected async Task<string[]> List(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var command = conn.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync()) values.Add(reader.GetValue(0).ToString());
        return values.ToArray();
    }

    protected Task<string[]> ColumnsOf(string table) => List(
        $"select column_name || ' ' || data_type from information_schema.columns where table_schema = '{SchemaName}' and table_name = '{table}' order by ordinal_position");

    protected Task<string[]> IndexesOf(string table) => List(
        $"select indexname from pg_indexes where schemaname = '{SchemaName}' and tablename = '{table}' order by 1");
}
