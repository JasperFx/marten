using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Xunit;

namespace MultiTenancyTests;

/// <summary>
///     #6420: the nodes of a store with several databases divide the slots of a database server through one table in one
///     database. Two stores stand for two nodes.
/// </summary>
[Collection("multi-tenancy")]
public class dividing_projection_builds_over_nodes: IAsyncLifetime
{
    private const string Schema = "build_slots";
    private const string MasterSchema = "build_slots_master";
    private static readonly string[] Databases = ["build_slots_a", "build_slots_b"];
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly string[] _connections = new string[Databases.Length];
    private DocumentStore _one = null!;
    private DocumentStore _two = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(Token);
            for (var i = 0; i < Databases.Length; i++)
            {
                _connections[i] = await TenantDatabases.CreateIfNotExistsAsync(conn, Databases[i]);
            }
        }

        await dropAsync();
        _one = node();
        _two = node();
    }

    public async ValueTask DisposeAsync()
    {
        _one.Dispose();
        _two.Dispose();
        await dropAsync();
    }

    private async Task dropAsync()
    {
        foreach (var connection in _connections.Append(ConnectionSource.ConnectionString))
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync(CancellationToken.None);
            await conn.DropSchemaAsync(Schema, CancellationToken.None);
            await conn.DropSchemaAsync(MasterSchema, CancellationToken.None);
        }
    }

    private DocumentStore node() => DocumentStore.For(opts =>
    {
        opts.DatabaseSchemaName = Schema;
        opts.DisableNpgsqlLogging = true;
        opts.Events.AddEventType<SlotsDivided>();
        opts.MultiTenantedWithShardedDatabases(x =>
        {
            x.ConnectionString = ConnectionSource.ConnectionString;
            x.SchemaName = MasterSchema;
            x.UseSmallestDatabaseAssignment();
            for (var i = 0; i < Databases.Length; i++) x.AddDatabase(Databases[i], _connections[i]);
        });
    });

    private static ProjectionBuildClaim claim(Guid owner, int running, int wanted, string server = "server") =>
        new(server, owner, running, wanted);

    private static async Task<int?> slotsOf(IDocumentStore node, ProjectionBuildClaim claim, int? limit = 4,
        TimeSpan? lease = null) =>
        (await node.Advanced.ProjectionBuildSlots.ClaimAsync(claim, limit, lease ?? Lease, Token)).Slots;

    [Fact]
    public async Task two_nodes_divide_a_server()
    {
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());

        (await slotsOf(_one, claim(one, 0, 10))).ShouldBe(4);

        // Nothing is left until the first node has given up what is too much
        (await slotsOf(_two, claim(two, 0, 10))).ShouldBe(0);
        (await slotsOf(_one, claim(one, 4, 10))).ShouldBe(2);
        (await slotsOf(_one, claim(one, 2, 10))).ShouldBe(2);
        (await slotsOf(_two, claim(two, 0, 10))).ShouldBe(2);

        // Another server has slots of its own, and a node that is done leaves nothing behind
        (await slotsOf(_two, claim(two, 0, 10, "other"))).ShouldBe(4);
        (await slotsOf(_one, claim(one, 0, 0))).ShouldBe(0);
        (await slotsOf(_two, claim(two, 2, 10))).ShouldBe(4);
    }

    [Fact]
    public async Task a_node_that_is_gone_frees_its_slots()
    {
        (await slotsOf(_one, claim(Guid.NewGuid(), 4, 4), lease: TimeSpan.FromMilliseconds(500))).ShouldBe(4);
        var other = claim(Guid.NewGuid(), 0, 4);
        (await slotsOf(_two, other)).ShouldBe(0);

        await Task.Delay(700, Token);
        (await slotsOf(_two, other)).ShouldBe(4);
    }

    [Fact]
    public async Task claims_at_the_same_time_never_add_up_to_more_than_the_limit()
    {
        var claims = Enumerable.Range(0, 24).Select(_ => claim(Guid.NewGuid(), 0, 3)).ToArray();

        var slots = await Task.WhenAll(claims.Select((x, i) => slotsOf(i % 2 == 0 ? _one : _two, x, 8)));

        slots.Sum().ShouldBe(8);
    }

    [Fact]
    public async Task a_limit_that_is_set_goes_for_every_node_and_before_the_configuration()
    {
        (await _one.Advanced.ProjectionBuildSlots.FetchLimitsAsync(Token)).ShouldBe(new ProjectionBuildLimits(null, null));

        await _one.Advanced.ProjectionBuildSlots.SetLimitsAsync(new ProjectionBuildLimits(3, 1), Token);

        var grant = await _two.Advanced.ProjectionBuildSlots.ClaimAsync(claim(Guid.NewGuid(), 0, 5), 4, Lease, Token);
        grant.ShouldBe(new ProjectionBuildGrant(1, new ProjectionBuildLimits(3, 1)));

        // Zero is no limit, and nothing goes back to the configuration
        await _one.Advanced.ProjectionBuildSlots.SetLimitsAsync(new ProjectionBuildLimits(null, 0), Token);
        (await slotsOf(_two, claim(Guid.NewGuid(), 0, 5))).ShouldBeNull();
        await _one.Advanced.ProjectionBuildSlots.SetLimitsAsync(new ProjectionBuildLimits(null, null), Token);
        (await slotsOf(_two, claim(Guid.NewGuid(), 0, 1))).ShouldBe(1);
    }

    [Fact]
    public async Task resetting_the_data_keeps_the_limits()
    {
        var limits = new ProjectionBuildLimits(2, 6);
        await _one.Advanced.ProjectionBuildSlots.SetLimitsAsync(limits, Token);

        await _one.Advanced.ResetAllData(Token);

        (await _two.Advanced.ProjectionBuildSlots.FetchLimitsAsync(Token)).ShouldBe(limits);
    }
}

public record SlotsDivided;
