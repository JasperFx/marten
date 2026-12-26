using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx.Events;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
/// #6462: FetchStreamStateAsync did not assert the store's stream identity, as FetchStreamAsync does.
/// The Guid overload on a string-keyed store reached Npgsql with a null parameter, and the string overload on
/// a Guid store answered null, even for the text of a stored stream's id. Both now throw the same
/// InvalidOperationException naming the stream identity setting that FetchStreamAsync throws, before anything
/// is sent. The null-to-exception half is a behavior change, taken in a minor release.
/// </summary>
public class Bug_6462_fetch_stream_state_asserts_stream_identity: OneOffConfigurationsContext
{
    [Fact]
    public async Task the_guid_overload_on_a_string_store_names_the_stream_identity_setting()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsString);

        var ct = TestContext.Current.CancellationToken;
        await using var query = theStore.QuerySession();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => query.Events.FetchStreamStateAsync(Guid.NewGuid(), ct));

        ex.Message.ShouldBe(EventGraph.StringIdentityMismatchMessage);
    }

    [Fact]
    public async Task the_guid_overload_through_the_read_only_event_store_on_a_string_store_names_the_setting()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsString);

        var ct = TestContext.Current.CancellationToken;
        await using var query = theStore.QuerySession();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => ((IReadOnlyEventStore)query.Events).FetchStreamStateAsync(Guid.NewGuid(), ct));

        ex.Message.ShouldBe(EventGraph.StringIdentityMismatchMessage);
    }

    [Fact]
    public void the_batched_guid_overload_on_a_string_store_names_the_stream_identity_setting()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsString);

        using var query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();

        // Refused when the item is added, before anything is sent
        var ex = Should.Throw<InvalidOperationException>(() => { batch.Events.FetchStreamState(Guid.NewGuid()); });

        ex.Message.ShouldBe(EventGraph.StringIdentityMismatchMessage);
    }

    [Fact]
    public async Task the_matching_overloads_still_find_their_streams()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsString);

        var ct = TestContext.Current.CancellationToken;
        var key = "stream-" + Guid.NewGuid().ToString("N");

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(key, new AEvent(), new BEvent());
            await session.SaveChangesAsync(ct);
        }

        await using var query = theStore.QuerySession();
        var state = await query.Events.FetchStreamStateAsync(key, ct);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(2);

        var batch = query.CreateBatchQuery();
        var batched = batch.Events.FetchStreamState(key);
        await batch.Execute(ct);
        (await batched).Version.ShouldBe(2);
    }

    [Fact]
    public async Task the_string_overload_on_a_guid_store_names_the_stream_identity_setting()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsGuid);

        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(id, new AEvent());
            await session.SaveChangesAsync(ct);
        }

        await using var query = theStore.QuerySession();

        // Answered null before #6462, even for the text of a stored stream's id
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => query.Events.FetchStreamStateAsync(id.ToString(), ct));

        ex.Message.ShouldBe(EventGraph.GuidIdentityMismatchMessage);
    }

    [Fact]
    public async Task the_string_overload_through_the_read_only_event_store_on_a_guid_store_names_the_setting()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsGuid);

        var ct = TestContext.Current.CancellationToken;
        await using var query = theStore.QuerySession();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => ((IReadOnlyEventStore)query.Events).FetchStreamStateAsync("some-key", ct));

        ex.Message.ShouldBe(EventGraph.GuidIdentityMismatchMessage);
    }

    [Fact]
    public void the_batched_string_overload_on_a_guid_store_names_the_stream_identity_setting()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsGuid);

        using var query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();

        var ex = Should.Throw<InvalidOperationException>(() => { batch.Events.FetchStreamState("some-key"); });

        ex.Message.ShouldBe(EventGraph.GuidIdentityMismatchMessage);
    }

    [Fact]
    public async Task the_guid_overloads_on_a_guid_store_still_find_their_streams()
    {
        StoreOptions(opts => opts.Events.StreamIdentity = StreamIdentity.AsGuid);

        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(id, new AEvent(), new BEvent());
            await session.SaveChangesAsync(ct);
        }

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamStateAsync(id, ct)).ShouldNotBeNull().Version.ShouldBe(2);
        (await query.Events.FetchStreamStateAsync(Guid.NewGuid(), ct)).ShouldBeNull();

        var batch = query.CreateBatchQuery();
        var batched = batch.Events.FetchStreamState(id);
        await batch.Execute(ct);
        (await batched).Version.ShouldBe(2);
    }
}
