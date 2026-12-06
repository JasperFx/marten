#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Events.TenantPartitioning;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace TenantPartitionedEventsTests.Migration;

public record Bug6240Driven(int Km);

public class Bug6240Trip
{
    public int Km { get; set; }

    public void Apply(Bug6240Driven e) => Km += e.Km;
}

/// <summary>
/// #6240: <see cref="ConjoinedToPartitionedMigration" /> copied each tenant through a bulk COPY whose column lists left
/// out <c>mt_events.is_skipped</c> and <c>mt_streams.created</c>, <c>timestamp</c> and <c>compacted_version</c>, so the
/// target took their defaults: a skipped event was applied again, every stream looked created at the migration, and
/// a compacted stream looked never compacted. The tenant's event count still matched, so the migration reported success.
/// </summary>
public class Bug_6240_migration_carries_stream_and_skip_state: IAsyncLifetime
{
    private readonly string _sourceSchema = $"bug6240_src_p{Environment.ProcessId}";
    private readonly string _targetSchema = $"bug6240_tgt_p{Environment.ProcessId}";

    private DocumentStore _source = null!;
    private DocumentStore _target = null!;

    private static DocumentStore buildStore(string schema, bool partitioned, int lockId,
        Action<StoreOptions>? configure = null)
    {
        return DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Events.StreamIdentity = StreamIdentity.AsGuid;
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;

            if (partitioned)
            {
                opts.Events.UseTenantPartitionedEvents = true;
                opts.Policies.AllDocumentsAreMultiTenanted();
            }

            opts.Events.AddEventType<Bug6240Driven>();
            opts.Projections.DaemonLockId = lockId;

            // 9.x: event skipping is off by default, and mt_events has no is_skipped column without it
            opts.Events.EnableEventSkippingInProjectionsOrSubscriptions = true;

            configure?.Invoke(opts);
        });
    }

    public async ValueTask InitializeAsync()
    {
        _source = buildStore(_sourceSchema, partitioned: false, lockId: 76240001);
        _target = buildStore(_targetSchema, partitioned: true, lockId: 76240002);

        await _source.Advanced.Clean.CompletelyRemoveAllAsync();
        await _target.Advanced.Clean.CompletelyRemoveAllAsync();
        await _source.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await _target.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public ValueTask DisposeAsync()
    {
        _source?.Dispose();
        _target?.Dispose();
        return default;
    }

    private Task migrateAsync(string tenant)
    {
        var migration = new ConjoinedToPartitionedMigration(_source, _target)
        {
            TenantIds = [tenant],

            // Smaller than the stream, so the copy runs over more than one page
            BatchSize = 2
        };

        return migration.ExecuteAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<bool[]> skippedFlagsAsync(string schema, string tenant, Guid streamId)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"select is_skipped from {schema}.mt_events where tenant_id = @t and stream_id = @s order by version", conn);
        cmd.Parameters.AddWithValue("t", tenant);
        cmd.Parameters.AddWithValue("s", streamId);

        var flags = new System.Collections.Generic.List<bool>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            flags.Add(reader.GetBoolean(0));
        }

        return flags.ToArray();
    }

    [Fact]
    public async Task a_skipped_event_stays_skipped()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"skip_{Guid.NewGuid():N}";
        var streamId = Guid.NewGuid();

        await using (var session = _source.LightweightSession(tenant))
        {
            session.Events.StartStream<Bug6240Trip>(streamId, new Bug6240Driven(0), new Bug6240Driven(100),
                new Bug6240Driven(1));
            await session.SaveChangesAsync(ct);
        }

        // The 100 was a mistake: it is retired without being deleted
        await using (var query = _source.QuerySession(tenant))
        {
            var wrong = (await query.Events.FetchStreamAsync(streamId, token: ct))[1].Sequence;
            await _source.Storage.Database.MarkEventsAsSkipped([wrong], ct);

            (await query.Events.AggregateStreamAsync<Bug6240Trip>(streamId, token: ct))!.Km.ShouldBe(1);
        }

        await migrateAsync(tenant);

        (await skippedFlagsAsync(_targetSchema, tenant, streamId)).ShouldBe([false, true, false]);

        await using var target = _target.QuerySession(tenant);
        (await target.Events.AggregateStreamAsync<Bug6240Trip>(streamId, token: ct))!.Km.ShouldBe(1);
    }

    [Fact]
    public async Task a_streams_created_and_last_modified_times_survive()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"times_{Guid.NewGuid():N}";
        var streamId = Guid.NewGuid();

        await using (var session = _source.LightweightSession(tenant))
        {
            session.Events.StartStream<Bug6240Trip>(streamId, new Bug6240Driven(1));
            await session.SaveChangesAsync(ct);
        }

        await using (var session = _source.LightweightSession(tenant))
        {
            session.Events.Append(streamId, new Bug6240Driven(2));
            await session.SaveChangesAsync(ct);
        }

        await using var sourceQuery = _source.QuerySession(tenant);
        var before = (await sourceQuery.Events.FetchStreamStateAsync(streamId, ct)).ShouldNotBeNull();
        before.LastTimestamp.ShouldBeGreaterThan(before.Created);

        await migrateAsync(tenant);

        await using var targetQuery = _target.QuerySession(tenant);
        var after = (await targetQuery.Events.FetchStreamStateAsync(streamId, ct)).ShouldNotBeNull();
        after.Created.ShouldBe(before.Created);
        after.LastTimestamp.ShouldBe(before.LastTimestamp);
    }

    [Fact]
    public async Task a_compacted_stream_keeps_its_compacted_version()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"compact_{Guid.NewGuid():N}";
        var streamId = Guid.NewGuid();

        await using (var session = _source.LightweightSession(tenant))
        {
            session.Events.StartStream<Bug6240Trip>(streamId, new Bug6240Driven(1), new Bug6240Driven(2),
                new Bug6240Driven(3));
            await session.SaveChangesAsync(ct);
        }

        await using (var session = _source.LightweightSession(tenant))
        {
            await session.Events.CompactStreamAsync<Bug6240Trip>(streamId);
            await session.SaveChangesAsync(ct);
        }

        await using (var sourceQuery = _source.QuerySession(tenant))
        {
            (await sourceQuery.Events.FetchStreamStateAsync(streamId, ct))!.CompactedVersion.ShouldBe(3);
        }

        await migrateAsync(tenant);

        await using var targetQuery = _target.QuerySession(tenant);
        var after = (await targetQuery.Events.FetchStreamStateAsync(streamId, ct)).ShouldNotBeNull();
        after.CompactedVersion.ShouldBe(3);
        (await targetQuery.Events.AggregateStreamAsync<Bug6240Trip>(streamId, token: ct))!.Km.ShouldBe(6);
    }

    [Fact]
    public void a_target_that_keeps_less_event_metadata_than_the_source_is_refused()
    {
        using var source = buildStore(_sourceSchema + "_md", partitioned: false, lockId: 76240003,
            opts => opts.Events.MetadataConfig.CorrelationIdEnabled = true);
        using var target = buildStore(_targetSchema + "_md", partitioned: true, lockId: 76240004);

        Should.Throw<InvalidOperationException>(() => new ConjoinedToPartitionedMigration(source, target))
            .Message.ShouldContain("correlation_id");
    }

    [Fact]
    public void a_target_without_event_skipping_is_refused_when_the_source_has_it()
    {
        using var source = buildStore(_sourceSchema + "_sk", partitioned: false, lockId: 76240005);
        using var target = buildStore(_targetSchema + "_sk", partitioned: true, lockId: 76240006,
            opts => opts.Events.EnableEventSkippingInProjectionsOrSubscriptions = false);

        Should.Throw<InvalidOperationException>(() => new ConjoinedToPartitionedMigration(source, target))
            .Message.ShouldContain("is_skipped");
    }

    [Fact]
    public async Task a_source_without_event_skipping_migrates_into_a_target_with_it()
    {
        // 9.x: the source has no is_skipped column at all, so the migration must not read one
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"noskip_{Guid.NewGuid():N}";
        var streamId = Guid.NewGuid();

        using var source = buildStore(_sourceSchema + "_ns", partitioned: false, lockId: 76240007,
            opts => opts.Events.EnableEventSkippingInProjectionsOrSubscriptions = false);
        using var target = buildStore(_targetSchema + "_ns", partitioned: true, lockId: 76240008);

        await source.Advanced.Clean.CompletelyRemoveAllAsync(ct);
        await target.Advanced.Clean.CompletelyRemoveAllAsync(ct);
        await source.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await target.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using (var session = source.LightweightSession(tenant))
        {
            session.Events.StartStream<Bug6240Trip>(streamId, new Bug6240Driven(1), new Bug6240Driven(2),
                new Bug6240Driven(3));
            await session.SaveChangesAsync(ct);
        }

        var migration = new ConjoinedToPartitionedMigration(source, target) { TenantIds = [tenant], BatchSize = 2 };
        await migration.ExecuteAsync(ct);

        (await skippedFlagsAsync(_targetSchema + "_ns", tenant, streamId)).ShouldBe([false, false, false]);

        await using var query = target.QuerySession(tenant);
        (await query.Events.AggregateStreamAsync<Bug6240Trip>(streamId, token: ct))!.Km.ShouldBe(6);
    }
}
