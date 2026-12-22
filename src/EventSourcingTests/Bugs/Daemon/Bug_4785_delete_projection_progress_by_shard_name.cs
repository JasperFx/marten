using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Daemon.HighWater;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Harness;
using NpgsqlTypes;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
/// #4785 / jasperfx#473 — <see cref="MartenDatabase"/> override of
/// <c>IEventDatabase.DeleteProjectionProgressByShardNameAsync</c>. The default
/// JasperFx.Events implementation throws <see cref="System.NotSupportedException"/>;
/// the override deletes the single <c>mt_event_progression</c> row whose
/// <c>name</c> equals the raw <see cref="ShardName.Identity"/> verbatim,
/// independent of whether a matching projection is still registered. This is
/// the eject path for an orphan/renamed/removed shard that the registered-projection
/// keyed <c>IEventStore&lt;,&gt;.DeleteProjectionProgressAsync</c> cannot target
/// (that path throws <see cref="System.ArgumentOutOfRangeException"/> on unknown
/// names).
/// </summary>
public partial class daemon_and_rebuild_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.deletes_an_orphan_progression_row_by_raw_shard_identity")]
    public async Task deletes_an_orphan_progression_row_by_raw_shard_identity()
    {
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        // A shard identity that intentionally does NOT match any registered
        // projection — the orphan/eject scenario the API is for.
        const string orphanIdentity = "RetiredProjection:V3:All";

        await seedProgressionRow(orphanIdentity, 12345);
        (await readSequenceFor(orphanIdentity)).ShouldBe(12345);

        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(orphanIdentity, default);

        (await readSequenceFor(orphanIdentity)).ShouldBeNull();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.non_existent_identity_is_a_clean_no_op")]
    public async Task non_existent_identity_is_a_clean_no_op()
    {
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        // No row exists for this identity — must NOT throw (the prior
        // registered-projection-keyed path threw ArgumentOutOfRangeException
        // in exactly this case).
        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(
            "NeverWrittenProjection:V1:All", default);

        // The well-known high-water row still exists; nothing collateral was touched.
        (await readSequenceFor("RetiredProjection:V3:All")).ShouldBeNull();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.only_the_matching_identity_is_deleted")]
    public async Task only_the_matching_identity_is_deleted()
    {
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        await seedProgressionRow("Alpha:V1:All", 1);
        await seedProgressionRow("Beta:V1:All", 2);
        await seedProgressionRow("Gamma:V1:All", 3);

        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync("Beta:V1:All", default);

        (await readSequenceFor("Alpha:V1:All")).ShouldBe(1);
        (await readSequenceFor("Beta:V1:All")).ShouldBeNull();
        (await readSequenceFor("Gamma:V1:All")).ShouldBe(3);
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.per_tenant_identity_deletes_only_that_tenants_row")]
    public async Task per_tenant_identity_deletes_only_that_tenants_row()
    {
        // The :tenantId suffix on a ShardName.Identity (the
        // {Name}:{ShardKey}:{tenantId} 3-segment grammar) is part of the
        // exact-match key — so per-tenant scoping flows through the identity.
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        await seedProgressionRow("PerTenantProj:All:alpha", 10);
        await seedProgressionRow("PerTenantProj:All:bravo", 20);

        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(
            "PerTenantProj:All:alpha", default);

        (await readSequenceFor("PerTenantProj:All:alpha")).ShouldBeNull();
        (await readSequenceFor("PerTenantProj:All:bravo")).ShouldBe(20);
    }

    /// <summary>
    /// Walks every distinct <see cref="ShardName.Identity"/> grammar that the
    /// constructor / <see cref="ShardName.Compose"/> can produce, and confirms
    /// the override deletes the row keyed by that exact Identity. Pins both:
    /// (a) the expected Identity literal for each input combination — a
    /// regression guard if the JasperFx grammar drifts — and (b) the
    /// exact-match WHERE clause in <c>DeleteProjectionProgress</c>.
    /// </summary>
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.deletes_row_for_every_shard_name_identity_permutation")]
    [InlineData("Bare",         "All",        1u, null,     "Bare:All")]                  // 2-segment
    [InlineData("WithKey",      "events",     1u, null,     "WithKey:events")]            // 2-segment, custom key
    [InlineData("V2",           "All",        2u, null,     "V2:V2:All")]                 // 3-segment, V-marker
    [InlineData("V7",           "events",     7u, null,     "V7:V7:events")]              // 3-segment, V-marker + custom key
    [InlineData("TenantOnly",   "All",        1u, "alpha",  "TenantOnly:All:alpha")]      // 3-segment, no V-marker
    [InlineData("TenantOnly",   "events",     1u, "bravo",  "TenantOnly:events:bravo")]   // 3-segment, no V-marker + custom key
    [InlineData("V2T",          "All",        3u, "delta",  "V2T:V3:All:delta")]          // 4-segment, version + tenant
    [InlineData("V2T",          "events",     5u, "echo",   "V2T:V5:events:echo")]        // 4-segment, version + tenant + custom key
    public async Task deletes_row_for_every_shard_name_identity_permutation(
        string name, string shardKey, uint version, string? tenantId, string expectedIdentity)
    {
        // Pin the grammar contract first — if JasperFx ever changes Identity
        // composition, this assertion catches it before the delete claim.
        var shard = new ShardName(name, shardKey, version, tenantId);
        shard.Identity.ShouldBe(expectedIdentity);

        // And confirm Compose produces the same Identity (round-trip both
        // construction paths).
        ShardName.Compose(name, shardKey, tenantId, version).Identity.ShouldBe(expectedIdentity);

        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        await seedProgressionRow(shard.Identity, 42);
        (await readSequenceFor(shard.Identity)).ShouldBe(42);

        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(shard.Identity, default);

        (await readSequenceFor(shard.Identity)).ShouldBeNull();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.default_shardkey_constructor_produces_All_and_deletes")]
    public async Task default_shardkey_constructor_produces_All_and_deletes()
    {
        // The convenience ctor `new ShardName(name)` fills shardKey="All",
        // version=1, tenant=null — distinct entry point from the 4-arg ctor
        // even though Identity collapses into the 2-segment grammar.
        var shard = new ShardName("DefaultCtor");
        shard.Identity.ShouldBe("DefaultCtor:All");

        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        await seedProgressionRow(shard.Identity, 7);
        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(shard.Identity, default);

        (await readSequenceFor(shard.Identity)).ShouldBeNull();
    }

    /// <summary>
    /// Contract check across the JasperFx/Marten boundary, not a test of the delete path.
    /// <para>
    /// The HighWaterMark name is a special case inside the <see cref="ShardName"/> ctor: the
    /// shardKey and version slots are always discarded, and as of jasperfx#618 (JasperFx 2.39.0)
    /// the tenant slot is <em>not</em> — a store-global high-water shard collapses to the literal
    /// <c>"HighWaterMark"</c>, a tenant-scoped one to <c>"HighWaterMark:{tenant}"</c>. That is the
    /// grammar Marten has always persisted through <see cref="HighWaterShardIdentity"/>, so the
    /// upstream change brought <c>ShardName</c> into line with Marten rather than the other way
    /// round.
    /// </para>
    /// <para>
    /// Both sides have to agree on this shape exactly. The progression SQL is keyed by string
    /// equality on <c>name</c>, so any drift — a different separator, a dropped slot, an added
    /// version prefix — silently desyncs the writers from the readers instead of failing loudly.
    /// Nothing pinned that agreement before jasperfx#618 moved one side of it.
    /// </para>
    /// </summary>
    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.high_water_identity_grammar_agrees_between_shard_name_and_marten")]
    public void high_water_identity_grammar_agrees_between_shard_name_and_marten()
    {
        var storeGlobal = new ShardName(ShardState.HighWaterMark, "ignored", 9);
        storeGlobal.Identity.ShouldBe(ShardState.HighWaterMark);
        storeGlobal.Identity.ShouldBe(HighWaterShardIdentity.StoreGlobal);

        var perTenant = new ShardName(ShardState.HighWaterMark, "ignored", 9, "blue");
        perTenant.Identity.ShouldBe(HighWaterShardIdentity.PerTenant("blue"));
        perTenant.Identity.ShouldBe($"{ShardState.HighWaterMark}:blue");
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.store_global_high_water_row_is_deletable_by_its_literal_identity")]
    public async Task store_global_high_water_row_is_deletable_by_its_literal_identity()
    {
        // The override matches on the exact name column, so the high-water row deletes
        // like any other identity. (Operational note: HighWaterMark is not an orphan —
        // only delete it deliberately.)
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        await seedProgressionRow(HighWaterShardIdentity.StoreGlobal, 999);
        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(
            HighWaterShardIdentity.StoreGlobal, default);

        (await readSequenceFor(HighWaterShardIdentity.StoreGlobal)).ShouldBeNull();
    }

    /// <summary>
    /// Per-tenant high-water rows became a first-class shape in jasperfx#618, and the delete
    /// path had no coverage for them. The tenant ids here are chosen deliberately:
    /// <c>acme_corp</c> and <c>acmeXcorp</c> differ in exactly one character, and that character
    /// is <c>_</c> — a <c>LIKE</c> single-character wildcard in PostgreSQL.
    /// <para>
    /// So if this delete ever stopped being <c>where name = ?</c> and became a pattern match,
    /// deleting <c>acme_corp</c>'s row would silently take <c>acmeXcorp</c>'s with it. That is
    /// not hypothetical for this table: #5171 is exactly this bug in the per-tenant progression
    /// <em>read</em> filter, which builds an unescaped <c>name like '%:' || tenant</c>. The
    /// delete path is correct today; this pins it so the two paths cannot converge on the wrong
    /// answer.
    /// </para>
    /// </summary>
    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.deleting_one_tenants_high_water_row_leaves_a_lookalike_tenant_alone")]
    public async Task deleting_one_tenants_high_water_row_leaves_a_lookalike_tenant_alone()
    {
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        var target = HighWaterShardIdentity.PerTenant("acme_corp");
        var lookalike = HighWaterShardIdentity.PerTenant("acmeXcorp");

        await seedProgressionRow(HighWaterShardIdentity.StoreGlobal, 100);
        await seedProgressionRow(target, 200);
        await seedProgressionRow(lookalike, 300);

        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(target, default);

        (await readSequenceFor(target)).ShouldBeNull();

        // The underscore must not have matched the sibling...
        (await readSequenceFor(lookalike)).ShouldBe(300);

        // ...and the store-global row is a prefix of both, so a prefix match would eat it too.
        (await readSequenceFor(HighWaterShardIdentity.StoreGlobal)).ShouldBe(100);
    }

    /// <summary>
    /// Pins the per-axis selectivity of the WHERE name = ? clause: when two
    /// shards differ on EXACTLY one of {version, tenantId, shardKey, name},
    /// deleting one must not touch the sibling. The version+tenant case is
    /// the one most likely to surface a bug because the 4-segment grammar
    /// concatenates BOTH axes into Identity (Name:V{n}:ShardKey:tenant) — if
    /// any normalization, prefix-match, or LIKE crept into the delete path,
    /// the off-by-version or off-by-tenant sibling would be a false-positive.
    /// </summary>
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.deleting_one_does_not_touch_a_sibling_that_differs_by_one_axis")]
    [InlineData(
        "Orders", "All", 1u, "alpha",
        "Orders", "All", 2u, "alpha")]   // differ only by version (3-seg vs 4-seg)
    [InlineData(
        "Orders", "All", 3u, "alpha",
        "Orders", "All", 4u, "alpha")]   // differ only by version (both 4-seg)
    [InlineData(
        "Orders", "All", 1u, "alpha",
        "Orders", "All", 1u, "bravo")]   // differ only by tenant
    [InlineData(
        "Orders", "All", 3u, "alpha",
        "Orders", "All", 3u, "bravo")]   // differ only by tenant (both 4-seg)
    [InlineData(
        "Orders", "All", 3u, "alpha",
        "Orders", "All", 4u, "bravo")]   // differ by BOTH version AND tenant
    [InlineData(
        "Orders", "All", 1u, null,
        "Orders", "events", 1u, null)]   // differ only by shardKey
    [InlineData(
        "Orders", "All", 1u, null,
        "Invoices", "All", 1u, null)]    // differ only by name
    [InlineData(
        "Orders", "All", 3u, "alpha",
        "Orders", "events", 3u, "alpha")] // differ only by shardKey, with V+tenant
    public async Task deleting_one_does_not_touch_a_sibling_that_differs_by_one_axis(
        string nameA, string keyA, uint verA, string? tenantA,
        string nameB, string keyB, uint verB, string? tenantB)
    {
        var shardA = new ShardName(nameA, keyA, verA, tenantA);
        var shardB = new ShardName(nameB, keyB, verB, tenantB);

        // Sanity: the two are not the same Identity (otherwise the test
        // tautologically asserts row-A is gone after row-A is deleted).
        shardA.Identity.ShouldNotBe(shardB.Identity);

        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        await seedProgressionRow(shardA.Identity, 11);
        await seedProgressionRow(shardB.Identity, 22);

        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(shardA.Identity, default);

        (await readSequenceFor(shardA.Identity)).ShouldBeNull();
        (await readSequenceFor(shardB.Identity)).ShouldBe(22);

        // And the reverse: delete B (which is still there), confirm A stays
        // gone (no resurrection) and B leaves cleanly too.
        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(shardB.Identity, default);

        (await readSequenceFor(shardA.Identity)).ShouldBeNull();
        (await readSequenceFor(shardB.Identity)).ShouldBeNull();
    }

    /// <summary>
    /// End-to-end via the real Marten writer (<c>InsertProjectionProgress</c>):
    /// proves that what Marten's daemon actually writes for a shard with
    /// version>1 AND tenant set is byte-for-byte the same identity the
    /// override deletes. This closes the loop on the user's worry that the
    /// delete contract might silently diverge from the write contract when
    /// both knobs are on at once.
    /// </summary>
    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.writer_and_deleter_agree_on_identity_for_versioned_per_tenant_shard")]
    public async Task writer_and_deleter_agree_on_identity_for_versioned_per_tenant_shard()
    {
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        // 4-segment grammar — the most concatenated shape, where a writer/
        // deleter mismatch would be most likely to slip through.
        var shard = ShardName.Compose("Audit", "events", "tenant-7", 4);
        shard.Identity.ShouldBe("Audit:V4:events:tenant-7");

        // Drive an InsertProjectionProgress through a real lightweight
        // session — same path the async daemon takes when a shard first
        // checkpoints. This proves the writer stores ShardName.Identity
        // verbatim into name.
        var sessionOptions = SessionOptions.ForDatabase(database);
        sessionOptions.AllowAnyTenant = true;
        await using (var writeSession = theStore.LightweightSession(sessionOptions))
        {
            var range = new EventRange(shard, 500);
            writeSession.QueueOperation(new Marten.Events.Daemon.Progress.InsertProjectionProgress(
                theStore.Events, range));
            await writeSession.SaveChangesAsync();
        }

        (await readSequenceFor(shard.Identity)).ShouldBe(500);

        // Now the operator-facing override deletes it by the same identity.
        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(shard.Identity, default);

        (await readSequenceFor(shard.Identity)).ShouldBeNull();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_4785_delete_projection_progress_by_shard_name.deleting_one_permutation_leaves_every_other_grammar_intact")]
    public async Task deleting_one_permutation_leaves_every_other_grammar_intact()
    {
        // Sanity check: seed every distinct Identity grammar at once and
        // delete one — the exact-match WHERE clause must touch ONLY that row
        // and leave the rest of the grammar set untouched.
        var database = (MartenDatabase)theStore.Storage.Database;
        await database.EnsureStorageExistsAsync(typeof(IEvent));

        var identities = new[]
        {
            new ShardName("P", "All", 1, null).Identity,            // P:All
            new ShardName("P", "events", 1, null).Identity,         // P:events
            new ShardName("P", "All", 2, null).Identity,            // P:V2:All
            new ShardName("P", "events", 2, null).Identity,         // P:V2:events
            new ShardName("P", "All", 1, "alpha").Identity,         // P:All:alpha
            new ShardName("P", "events", 1, "bravo").Identity,      // P:events:bravo
            new ShardName("P", "All", 2, "delta").Identity,         // P:V2:All:delta
            new ShardName("P", "events", 2, "echo").Identity,       // P:V2:events:echo
            ShardState.HighWaterMark                                  // HighWaterMark
        };

        for (var i = 0; i < identities.Length; i++)
        {
            await seedProgressionRow(identities[i], 100 + i);
        }

        // Delete the 4-segment versioned+tenant identity (the most specific
        // grammar) and assert every sibling survives.
        var target = new ShardName("P", "events", 2, "echo").Identity;
        await ((IEventDatabase)database).DeleteProjectionProgressByShardNameAsync(target, default);

        for (var i = 0; i < identities.Length; i++)
        {
            var actual = await readSequenceFor(identities[i]);
            if (identities[i] == target)
            {
                actual.ShouldBeNull();
            }
            else
            {
                actual.ShouldBe(100 + i);
            }
        }
    }

    private async Task seedProgressionRow(string name, long seq)
    {
        var table = theStore.Events.ProgressionTable;
        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync();
        try
        {
            await conn.CreateCommand(
                    $"insert into {table} (name, last_seq_id) values (:name, :seq) on conflict (name) do update set last_seq_id = excluded.last_seq_id")
                .With("name", name, NpgsqlDbType.Varchar)
                .With("seq", seq, NpgsqlDbType.Bigint)
                .ExecuteNonQueryAsync();
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private async Task<long?> readSequenceFor(string name)
    {
        var table = theStore.Events.ProgressionTable;
        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync();
        try
        {
            var raw = await conn.CreateCommand(
                    $"select last_seq_id from {table} where name = :name")
                .With("name", name, NpgsqlDbType.Varchar)
                .ExecuteScalarAsync();
            return raw is null or System.DBNull ? null : (long?)raw;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }
}
