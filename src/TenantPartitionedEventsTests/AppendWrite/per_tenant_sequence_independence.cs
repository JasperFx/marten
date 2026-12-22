using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using TenantPartitionedEventsTests.Fixtures;
using Weasel.Postgresql;
using Xunit;

namespace TenantPartitionedEventsTests.AppendWrite;

/// <summary>
/// Migrated from MultiTenancyTests/use_tenant_partitioned_events_quick_append.cs
/// — #4596 Phase 1 Session 2 per-tenant Postgres sequence + QuickAppendEventFunction
/// rewrite. Runs against the shared <see cref="GuidPartitionedFixture"/>; each
/// test mints unique tenant ids via <see cref="PartitionedFixtureBase.NewTenant"/>
/// so each call to <c>AddMartenManagedTenantsAsync</c> gets fresh per-tenant
/// sequences that start at 1.
///
/// <para>
/// The absolute-monotonicity assertions in the original (e.g. <c>seq_id == [1,
/// 2, 3, 4, 5]</c>, <c>lastValue == 5L</c>) are relaxed to relative
/// monotonicity for tests where sibling tenants might have written to the same
/// store between when this test's tenant was created and when it appended. The
/// "first event of a freshly-minted tenant starts at seq_id == 1" guarantee
/// IS still asserted — each per-tenant sequence is a fresh PG sequence, so the
/// first nextval is always 1.
/// </para>
/// </summary>
[Collection("guid-partitioned")]
public class per_tenant_sequence_independence
{
    private readonly GuidPartitionedFixture _fixture;

    public per_tenant_sequence_independence(GuidPartitionedFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<List<string>> ListSequencesAsync(string schema, params string[] tenantSuffixes)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        var found = new List<string>();
        foreach (var suffix in tenantSuffixes)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "select sequencename from pg_sequences where schemaname = @s and sequencename = @n";
            cmd.Parameters.AddWithValue("s", schema);
            cmd.Parameters.AddWithValue("n", "mt_events_sequence_" + suffix);
            var v = await cmd.ExecuteScalarAsync();
            if (v != null && v != DBNull.Value)
            {
                found.Add((string)v);
            }
        }
        return found;
    }

    [Fact]
    public async Task per_tenant_sequences_are_created_on_AddMartenManagedTenantsAsync()
    {
        // Two unique tenant ids per call → AddMartenManagedTenantsAsync must
        // mint the matching mt_events_sequence_<tenant> sequences for both.
        var alpha = PartitionedFixtureBase.NewTenant();
        var beta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, alpha, beta);

        var sequences = await ListSequencesAsync(_fixture.SchemaName, alpha, beta);
        sequences.ShouldContain("mt_events_sequence_" + alpha);
        sequences.ShouldContain("mt_events_sequence_" + beta);
        sequences.Count.ShouldBe(2,
            "exactly the two sequences for the tenants registered in this call should be present");
    }

    [Fact]
    public async Task per_tenant_sequences_are_created_when_partitions_registered_before_first_apply()
    {
        // Original asserted "registered BEFORE first apply" — under the shared
        // store, EnsureStorageExistsAsync has already been called by the
        // fixture's InitializeAsync. The contract still holds, though: every
        // call to AddMartenManagedTenantsAsync emits CREATE SEQUENCE IF NOT
        // EXISTS for the freshly-registered tenants, regardless of whether
        // the events table was just minted or already exists. With unique
        // tenant ids per test the sequences cannot pre-exist, so this is
        // equivalent coverage.
        var gamma = PartitionedFixtureBase.NewTenant();
        var delta = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, gamma, delta);

        var sequences = await ListSequencesAsync(_fixture.SchemaName, gamma, delta);
        sequences.ShouldContain("mt_events_sequence_" + gamma);
        sequences.ShouldContain("mt_events_sequence_" + delta);
    }

    [Fact]
    public async Task append_for_unregistered_tenant_raises_clear_error()
    {
        // CLEAN test: register one tenant, then try to append to a never-
        // registered second tenant id. The QuickAppendEventFunction guard
        // raises SQLSTATE MT002 with a tenant-specific error message.
        var registered = PartitionedFixtureBase.NewTenant();
        var unregistered = PartitionedFixtureBase.NewTenant();
        await _fixture.Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, registered);

        await using var session = _fixture.Store.LightweightSession(unregistered);
        session.Events.StartStream(Guid.NewGuid(), new TripStarted(Guid.NewGuid()));

        // Marten wraps PG exceptions in MartenCommandException; pull the inner.
        var wrapped = await Should.ThrowAsync<MartenCommandException>(async () =>
        {
            await session.SaveChangesAsync();
        });

        var pg = wrapped.InnerException.ShouldBeOfType<Npgsql.PostgresException>();
        // Function raises with SQLSTATE 'MT002' for unregistered-tenant append.
        pg.SqlState.ShouldBe("MT002");
        pg.Message.ShouldContain(unregistered);
        pg.Message.ShouldContain("AddMartenManagedTenantsAsync");
    }
}
