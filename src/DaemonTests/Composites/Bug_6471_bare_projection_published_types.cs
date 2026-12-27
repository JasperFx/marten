using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace DaemonTests.Composites;

/// <summary>
/// #6471: a bare <see cref="IProjection" /> says what it writes by implementing <see cref="IPublishesTypes" />. That was
/// honored for one registered on its own and ignored for a member of a composite, so a composite rebuild left the
/// member's documents in place and replayed every event on top of them.
/// </summary>
public class Bug_6471_bare_projection_published_types: HostedStoreContext
{
    private const string CompositeName = "Published6471";

    public enum Registration
    {
        Instance,
        ScopedService,
        SingletonService
    }

    private async Task<IDocumentStore> startAsync(Registration registration)
    {
        var host = await StartHostAsync(opts =>
                opts.Projections.CompositeProjectionFor(CompositeName, composite =>
                {
                    switch (registration)
                    {
                        case Registration.Instance:
                            composite.Add(new Published6471Projection());
                            break;
                        case Registration.ScopedService:
                            composite.AddProjectionWithServices<Published6471Projection>(ServiceLifetime.Scoped);
                            break;
                        case Registration.SingletonService:
                            composite.AddProjectionWithServices<Published6471Projection>(ServiceLifetime.Singleton);
                            break;
                    }
                }),
            configureMarten: marten => marten.ApplyAllDatabaseChangesOnStartup());

        var store = host.Services.GetRequiredService<IDocumentStore>();
        await store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);
        return store;
    }

    [Theory]
    [InlineData(Registration.Instance)]
    [InlineData(Registration.ScopedService)]
    [InlineData(Registration.SingletonService)]
    public async Task the_member_reports_what_it_publishes(Registration registration)
    {
        var store = await startAsync(registration);

        var member = ((DocumentStore)store).Options.Projections.All.OfType<CompositeProjection>()
            .Single(x => x.Name == CompositeName).AllProjections().Single();

        member.Options.CleanUps.OfType<DeleteDocuments>().Select(x => x.DocumentType)
            .ShouldBe([typeof(Published6471Count)]);
    }

    [Theory]
    [InlineData(Registration.Instance)]
    [InlineData(Registration.ScopedService)]
    [InlineData(Registration.SingletonService)]
    public async Task a_rebuild_does_not_count_the_events_twice(Registration registration)
    {
        var store = await startAsync(registration);
        Guid streamId;

        await using (var session = store.LightweightSession())
        {
            streamId = session.Events.StartStream(new Published6471Happened(), new Published6471Happened()).Id;
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using (var daemon = await store.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            await daemon.WaitForNonStaleData(30.Seconds());
            await daemon.StopAllAsync();
        }

        (await countAsync(store, streamId)).ShouldBe(2);

        using (var daemon = await store.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync(CompositeName, 60.Seconds(), TestContext.Current.CancellationToken);
        }

        (await countAsync(store, streamId)).ShouldBe(2);
    }

    // The wrapper builds a scoped projection early only when it declares something. This one cannot be built while the
    // store that its constructor takes is still being built.
    [Fact]
    public async Task a_scoped_projection_that_takes_the_store_and_declares_nothing_still_starts()
    {
        var host = await StartHostAsync(opts =>
                opts.Projections.CompositeProjectionFor(CompositeName,
                    composite => composite.AddProjectionWithServices<StoreUsing6471Projection>(ServiceLifetime.Scoped)),
            configureMarten: marten => marten.ApplyAllDatabaseChangesOnStartup());

        var store = host.Services.GetRequiredService<IDocumentStore>();
        await store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(new Published6471Happened());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await daemon.WaitForNonStaleData(30.Seconds());

        await using var query = store.QuerySession();
        (await query.Query<Published6471Count>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    private static async Task<int> countAsync(IDocumentStore store, Guid id)
    {
        await using var query = store.QuerySession();
        var document = await query.LoadAsync<Published6471Count>(id, TestContext.Current.CancellationToken);
        return document.ShouldNotBeNull().Count;
    }
}

public record Published6471Happened;

public class Published6471Count
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public class Published6471Projection: IProjection, IPublishesTypes
{
    public IEnumerable<Type> PublishedTypes() => [typeof(Published6471Count)];

    public async Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events,
        CancellationToken cancellation)
    {
        foreach (var stream in events.Where(x => x.Data is Published6471Happened).GroupBy(x => x.StreamId))
        {
            var document = await operations.LoadAsync<Published6471Count>(stream.Key, cancellation)
                           ?? new Published6471Count { Id = stream.Key };

            document.Count += stream.Count();
            operations.Store(document);
        }
    }
}

public class StoreUsing6471Projection: IProjection
{
    private readonly IDocumentStore _store;

    public StoreUsing6471Projection(IDocumentStore store)
    {
        _store = store;
    }

    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events,
        CancellationToken cancellation)
    {
        _store.ShouldNotBeNull();

        foreach (var e in events.Where(x => x.Data is Published6471Happened))
        {
            operations.Store(new Published6471Count { Id = e.StreamId, Count = 1 });
        }

        return Task.CompletedTask;
    }
}
