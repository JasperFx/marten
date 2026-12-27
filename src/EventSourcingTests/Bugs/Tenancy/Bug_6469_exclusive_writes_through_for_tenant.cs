using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.FetchForWriting;
using JasperFx.Events;
using Marten.Storage;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6469: under conjoined tenancy, <c>AppendExclusive</c> and <c>FetchForExclusiveWriting</c> through
///     <c>session.ForTenant(...)</c> started a transaction on a connection lifetime only the nested session held, so
///     the root session's <c>SaveChangesAsync</c> wrote on another connection and waited on the row lock its own
///     session held until the command timed out. A nested session now uses its root session's lifetime.
/// </summary>
public class Bug_6469_exclusive_writes_through_for_tenant: OneOffConfigurationsContext
{
    private async Task<Guid> startStream()
    {
        StoreOptions(opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            // so a regression fails in seconds rather than after the default 30
            opts.CommandTimeout = 5;
        });

        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession("green");
        session.Events.StartStream<SimpleAggregate>(id, new AEvent());
        await session.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task append_exclusive_through_for_tenant_then_save()
    {
        var id = await startStream();

        await using (var session = theStore.LightweightSession())
        {
            await session.ForTenant("green").Events.AppendExclusive(id, new BEvent());
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession("green");
        (await query.Events.FetchStreamAsync(id)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task fetch_for_exclusive_writing_through_for_tenant_then_save()
    {
        var id = await startStream();

        await using (var session = theStore.LightweightSession())
        {
            var stream = await session.ForTenant("green").Events.FetchForExclusiveWriting<SimpleAggregate>(id);
            stream.Aggregate.ShouldNotBeNull().ACount.ShouldBe(1);
            stream.AppendOne(new BEvent());
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession("green");
        (await query.Events.FetchStreamAsync(id)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task the_root_session_and_the_nested_session_share_one_transaction()
    {
        var id = await startStream();

        await using var session = theStore.LightweightSession();
        await session.ForTenant("green").Events.AppendExclusive(id, new BEvent());

        // The row lock is held by the root session's transaction, so a document stored through the root session goes
        // out in the same commit as the nested session's event
        var target = Target.Random();
        session.Store(target);
        await session.SaveChangesAsync();

        await using var query = theStore.QuerySession("green");
        (await query.Events.FetchStreamAsync(id)).Count.ShouldBe(2);
        (await query.LoadAsync<Target>(target.Id)).ShouldNotBeNull();
    }
}
