using System;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Services;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

public record Bug6411Incremented(Guid Id);

public class Bug6411Aggregate
{
    public Guid Id { get; set; }
    public int Count { get; set; }
    public long Version { get; set; }

    public void Apply(Bug6411Incremented _)
    {
        Count++;
        Version++;
    }
}

/// <summary>
///     #6411: with <c>UseIdentityMapForAggregates = false</c> (the default), an inline snapshot loaded its
///     baseline on a connection of its own. Inside a transaction the caller owns
///     (<c>SessionOptions.ForTransaction</c>), the second <c>SaveChangesAsync()</c> could not see the
///     snapshot the first one wrote, so it applied its event to the snapshot from before the transaction and
///     overwrote the document with a stale count while the stream held every event.
/// </summary>
public partial class aggregation_projection_regressions
{
    [Theory(DisplayName = "EventSourcingTests.Bugs.Bug_6411_inline_snapshot_in_a_caller_owned_transaction.two_saves_in_one_external_transaction")]
    [InlineData(DocumentTracking.None)]
    [InlineData(DocumentTracking.IdentityOnly)]
    [InlineData(DocumentTracking.DirtyTracking)]
    public async Task inline_snapshot_sees_an_earlier_save_in_the_same_external_transaction(DocumentTracking tracking)
    {
        var ct = TestContext.Current.CancellationToken;

        StoreOptions(opts =>
        {
            opts.Events.UseIdentityMapForAggregates = false;
            opts.Projections.Snapshot<Bug6411Aggregate>(SnapshotLifecycle.Inline);
        });

        var id = Guid.NewGuid();
        await using (var seed = theStore.LightweightSession())
        {
            seed.Events.StartStream<Bug6411Aggregate>(id, new Bug6411Incremented(id));
            await seed.SaveChangesAsync(ct);
        }

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            var sessionOptions = SessionOptions.ForTransaction(tx);
            sessionOptions.Tracking = tracking;
            await using var session = theStore.OpenSession(sessionOptions);

            var aggregate = await session.LoadAsync<Bug6411Aggregate>(id, ct);
            aggregate.ShouldNotBeNull();
            aggregate.Count.ShouldBe(1);

            var first = new Bug6411Incremented(id);
            aggregate.Apply(first);
            session.Events.Append(id, aggregate.Version, first);
            await session.SaveChangesAsync(ct);

            var second = new Bug6411Incremented(id);
            aggregate.Apply(second);
            session.Events.Append(id, aggregate.Version, second);
            await session.SaveChangesAsync(ct);

            await tx.CommitAsync(ct);
        }

        await using var verify = theStore.QuerySession();
        var stored = await verify.LoadAsync<Bug6411Aggregate>(id, ct);
        var rebuilt = await verify.Events.AggregateStreamAsync<Bug6411Aggregate>(id, token: ct);

        rebuilt!.Count.ShouldBe(3);
        stored!.Count.ShouldBe(3);
    }
}
