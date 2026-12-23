using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Schema;
using Marten.Services;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     The total of a customer, as version 1 stored it: under another type, with another shape
/// </summary>
public class CustomerTotalV1
{
    public string Id { get; set; }
    public int Sum { get; set; }
    public string By { get; set; }
}

public partial class CustomerTotalV1Projection: MultiStreamProjection<CustomerTotalV1, string>
{
    public CustomerTotalV1Projection()
    {
        Name = "CustomerTotal";
        Identity<Updated<OrderDetail>>(x => x.Entity.Customer);
    }

    public override CustomerTotalV1 Evolve(CustomerTotalV1 snapshot, string id, IEvent e)
    {
        snapshot ??= new CustomerTotalV1 { Id = id };
        if (e.Data is Updated<OrderDetail> detail) snapshot.Sum = detail.Entity.Amount;
        snapshot.By = "the old code";
        return snapshot;
    }
}

public class OrderCount
{
    public string Id { get; set; }
    public int Placed { get; set; }
    public string By { get; set; }
}

public partial class OrderCountProjection: MultiStreamProjection<OrderCount, string>
{
    private readonly string _by;

    public OrderCountProjection(): this("default")
    {
    }

    public OrderCountProjection(string by)
    {
        _by = by;
        Identity<OrderPlaced>(x => x.Customer);
    }

    public override OrderCount Evolve(OrderCount snapshot, string id, IEvent e)
    {
        snapshot ??= new OrderCount { Id = id };
        if (e.Data is OrderPlaced) snapshot.Placed++;
        snapshot.By = _by;
        return snapshot;
    }
}

/// <summary>
///     marten#6420: a composite whose prior version does not consist of the same members
/// </summary>
public class members_that_differ_between_two_versions: CompositeContext
{
    private readonly Guid _order = Guid.NewGuid();

    private async Task<T> load<T>(string id, params ProjectionVersionSelector[] versions) where T : notnull
    {
        await using var session = theStore.QuerySession(Reading(versions));
        return await session.LoadAsync<T>(id);
    }

    [Fact]
    public async Task a_member_that_is_new()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();

        NextRelease(opts => Orders(opts, "release 2", 2, p =>
        {
            p.Add(new OrderCountProjection("release 2"));
            p.KeepPriorVersion(1, prior => prior.Without<OrderCountProjection>());
        }));

        // There is no prior version of it to read instead
        var e = await Should.ThrowAsync<ProjectionVersionNotReadyException>(() => load<OrderCount>("blue"));
        e.ProjectionName.ShouldBe("Orders");

        await CatchUp();
        (await load<OrderCount>("blue")).Placed.ShouldBe(1);
        (await load<OrderCount>("blue", NewOrders)).Placed.ShouldBe(1);
        (await List($"select table_name from information_schema.tables where table_schema = '{SchemaName}' and table_name like 'mt_doc_ordercount%'"))
            .ShouldBe(["mt_doc_ordercount_2"]);

        await Place(Guid.NewGuid(), "blue", 5);
        await CatchUp();
        (await load<OrderCount>("blue")).Placed.ShouldBe(2);
        (await Progress()).ShouldNotContain(x => x.StartsWith("OrderCount:All"));
        (await load<CustomerTotal>("blue")).Orders.Count.ShouldBe(2);
    }

    private async Task<string> refused(Action<StoreOptions> configure)
    {
        NextRelease(configure);
        var e = await Should.ThrowAsync<PriorProjectionMembersException>(async () => await CatchUp());
        e.ProjectionName.ShouldBe("Orders");
        e.PriorVersion.ShouldBe(1u);
        return e.Problems.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_member_that_is_new_and_that_nobody_mentioned()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();

        (await refused(opts => Orders(opts, "release 2", 2, p =>
        {
            p.Add(new OrderCountProjection("release 2"));
            p.KeepPriorVersion(1);
        }))).ShouldContain("prior.Without<OrderCountProjection>()");
    }

    [Fact]
    public async Task a_member_that_is_said_to_be_new_and_is_not()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();

        (await refused(opts => Orders(opts, "release 2", 2,
                p => p.KeepPriorVersion(1, prior => prior.Without<CustomerTotalProjection>()))))
            .ShouldContain("'CustomerTotal' is in version 1");
    }

    [Fact]
    public async Task a_member_that_was_removed_and_that_nobody_mentioned()
    {
        StoreOptions(opts =>
        {
            Orders(opts, "release 1", 1, p => p.Add(new OrderCountProjection("release 1")));

            // Not a member, and at the same event as the composite
            opts.Projections.Add(new TallyProjection("release 1"), ProjectionLifecycle.Async);
        });
        await Place(_order, "blue", 1);
        await CatchUp();

        (await refused(opts => Orders(opts, "release 2", 2, p => p.KeepPriorVersion(1))))
            .ShouldContain("prior.Without(\"OrderCount\")");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_member_that_the_new_version_does_not_have(bool keepUpToDate)
    {
        StoreOptions(opts => Orders(opts, "release 1", 1, p => p.Add(new OrderCountProjection("release 1"))));
        await Place(_order, "blue", 1);
        await CatchUp();

        NextRelease(opts => Orders(opts, "release 2", 2, p => p.KeepPriorVersion(1, prior =>
        {
            if (keepUpToDate) prior.Add(new OrderCountProjection("still"));
            else prior.Without("OrderCount");
        })));

        await CatchUp();
        await Place(Guid.NewGuid(), "blue", 5);
        await CatchUp();

        (await load<CustomerTotal>("blue")).Orders.Count.ShouldBe(2);
        (await load<CustomerTotal>("blue", NewOrders)).Orders.Count.ShouldBe(2);

        if (keepUpToDate)
        {
            var count = await load<OrderCount>("blue");
            count.Placed.ShouldBe(2);
            count.By.ShouldBe("still");
            var e = await Should.ThrowAsync<InvalidOperationException>(() => load<OrderCount>("blue", NewOrders));
            e.Message.ShouldContain("not part of the new version");
        }

        (await List($"select table_name from information_schema.tables where table_schema = '{SchemaName}' and table_name like 'mt_doc_ordercount%'"))
            .ShouldBe(["mt_doc_ordercount"]);
        (await Progress()).ShouldNotContain(x => x.StartsWith("OrderCount:V2"));
    }

    [Fact]
    public async Task a_member_with_another_document_type_in_the_prior_version()
    {
        // Release 1 had the old shape in a class with the name that the new shape has now
        StoreOptions(opts =>
        {
            opts.Schema.For<CustomerTotalV1>().DocumentAlias("customertotal");
            opts.Projections.CompositeProjectionFor("Orders", p =>
            {
                p.Version = 3;
                p.Add(new OrderProjection("release 1"));
                p.Add(new OrderDetailProjection("release 1"), 2);
                p.Add(new CustomerTotalV1Projection(), 3);
            });
        });
        await Place(_order, "blue", 7);
        await CatchUp();

        NextRelease(opts => Orders(opts, "release 2", 4, p => p.KeepPriorVersion(3, prior =>
            prior.Replace<CustomerTotalProjection, CustomerTotalV1Projection>())));
        await CatchUp();
        await Append(_order, new OrderChanged(8));
        await CatchUp();

        // The table that release 1 made, with the projection of release 1
        theStore.Options.Storage.MappingFor(typeof(CustomerTotalV1)).TableName.Name.ShouldBe("mt_doc_customertotal_3");
        var old = await load<CustomerTotalV1>("blue");
        old.Sum.ShouldBe(8);
        old.By.ShouldBe("the old code");

        (await load<CustomerTotal>("blue", NewOrders)).Orders[_order].ShouldBe(8);
        (await List($"select table_name from information_schema.tables where table_schema = '{SchemaName}' and table_name like 'mt_doc_customertotal%' order by 1"))
            .ShouldBe(["mt_doc_customertotal_3", "mt_doc_customertotal_4"]);
    }

    [Fact]
    public async Task aggregating_and_fetching_uses_the_code_of_the_version_that_is_read()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(_order, "blue", 1);
        await CatchUp();

        NextRelease(opts => Orders(opts, "release 2", 2, p =>
            p.KeepPriorVersion(1, prior => prior.Replace<OrderProjection>(new OrderProjection("prior")))));
        await CatchUp();
        await Append(_order, new OrderChanged(2)); // The documents are behind now

        foreach (var (selectors, by) in new[]
                 {
                     (Array.Empty<ProjectionVersionSelector>(), "prior"), ([NewOrders], "release 2")
                 })
        {
            await using var session = theStore.LightweightSession(Reading(selectors));
            (await session.Events.AggregateStreamAsync<Order>(_order)).By.ShouldBe(by);
            (await session.Events.FetchLatest<Order>(_order)).ShouldSatisfyAllConditions(
                x => x.By.ShouldBe(by), x => x.Amount.ShouldBe(2));
            (await session.Events.FetchForWriting<Order>(_order)).Aggregate.By.ShouldBe(by);
        }
    }

    [Fact]
    public async Task a_snapshot_member()
    {
        void configure(StoreOptions opts, uint version, bool keep) => opts.Projections.CompositeProjectionFor(
            "Baskets", p =>
            {
                p.Version = version;
                p.Snapshot<Basket>();
                if (keep) p.KeepPriorVersion(version - 1);
            });

        StoreOptions(opts => configure(opts, 1, false));
        await Place(_order, "blue", 1);
        await CatchUp();
        NextRelease(opts => configure(opts, 2, true));
        await CatchUp();
        await Append(_order, new OrderChanged(9));
        await CatchUp();

        foreach (var selectors in new ProjectionVersionSelector[][] { [], [ProjectionVersionSelector.New("Baskets")] })
        {
            await using var session = theStore.QuerySession(Reading(selectors));
            (await session.LoadAsync<Basket>(_order)).Amount.ShouldBe(9);
        }
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    public async Task a_member_from_the_container(ServiceLifetime lifetime)
    {
        await theStore.Advanced.Clean.CompletelyRemoveAllAsync();

        async Task<IHost> start(uint version, bool keep) => await Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<Names>();
            if (lifetime == ServiceLifetime.Singleton) services.AddSingleton<RememberingProjection>();
            services.AddMarten(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = SchemaName;
                opts.DisableNpgsqlLogging = true;
                opts.Projections.CompositeProjectionFor("Remembering", p =>
                {
                    p.Version = version;
                    p.AddProjectionWithServices<RememberingProjection>(lifetime);
                    if (keep) p.KeepPriorVersion(version - 1);
                });
            });
        }).StartAsync();

        using (var host = await start(1, false))
        {
            await using var session = host.DocumentStore().LightweightSession();
            session.Events.StartStream(_order, new OrderPlaced("blue", 1));
            await session.SaveChangesAsync();
            using var daemon = await host.DocumentStore().BuildProjectionDaemonAsync();
            await daemon.CatchUpAsync(CancellationToken.None);
        }

        using (var host = await start(2, true))
        {
            using var daemon = await host.DocumentStore().BuildProjectionDaemonAsync();
            await daemon.CatchUpAsync(CancellationToken.None);
            for (var i = 0; i < 2; i++)
            {
                await using var session = host.DocumentStore().LightweightSession();
                session.Events.Append(_order, new OrderChanged(5 + i));
                await session.SaveChangesAsync();
                await daemon.CatchUpAsync(CancellationToken.None);
            }

            await using var served = host.DocumentStore().QuerySession();
            await using var built = host.DocumentStore().QuerySession(Reading(ProjectionVersionSelector.New("Remembering")));
            var prior = await served.LoadAsync<Remembered>(_order);
            var next = await built.LoadAsync<Remembered>(_order);

            next.Service.ShouldBe("from the container");
            if (lifetime == ServiceLifetime.Singleton)
            {
                // Release 1 saw 1, and this instance only what came after. The other version saw all three.
                prior.Seen.ShouldBe(2);
                next.Seen.ShouldBe(3);
            }
        }
    }

    [Fact]
    public void a_document_of_an_event_projection_needs_a_table_for_each_version()
    {
        var e = Should.Throw<InvalidProjectionException>(() => StoreOptions(opts =>
            Orders(opts, "release 2", 2, p =>
            {
                p.Add(new OrderNoteProjection("release 2"));
                p.KeepPriorVersion(1);
            })));

        e.Message.ShouldContain("VersionDocument<OrderNote>(2)");
    }

    [Fact]
    public async Task an_event_projection_with_a_table_for_each_version()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1, p => p.Add(new OrderNoteProjection("release 1"))));
        await Place(_order, "blue", 1);
        await CatchUp();

        for (uint version = 2; version < 4; version++)
        {
            var release = "release " + version;
            var number = version;
            NextRelease(opts => Orders(opts, release, number, p =>
            {
                p.Add(new OrderNoteProjection(release));
                p.VersionDocument<OrderNote>(2);
                p.KeepPriorVersion(number - 1);
            }));
            await CatchUp();

            (await List($"select data ->> 'By' from {SchemaName}.{(version == 2 ? "mt_doc_ordernote" : "mt_doc_ordernote_2")}"))
                .ShouldBe(["release " + (version - 1)]);
            (await List($"select data ->> 'By' from {SchemaName}.mt_doc_ordernote_{version}")).ShouldBe([release]);
        }

        // It stays there once the prior version is not kept any more
        NextRelease(opts => Orders(opts, "release 4", 3, p =>
        {
            p.Add(new OrderNoteProjection("release 4"));
            p.VersionDocument<OrderNote>(2);
        }));
        await using var session = theStore.QuerySession();
        (await session.Query<OrderNote>().SingleAsync()).By.ShouldBe("release 3");
    }

    [Fact]
    public void a_projection_that_does_not_say_what_it_writes()
    {
        Should.Throw<InvalidProjectionException>(() => StoreOptions(opts => Orders(opts, "release 2", 2, p =>
        {
            p.Add(new SilentProjection());
            p.KeepPriorVersion(1);
        }))).Message.ShouldContain("does not say what it writes");

        Should.NotThrow(() => StoreOptions(opts => Orders(opts, "release 2", 2, p =>
        {
            p.Add(new SilentProjection());
            p.KeepPriorVersion(1, prior => prior.Without<SilentProjection>());
        })));
    }

    internal class SilentProjection: IProjection
    {
        public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task events_by_tag_are_those_of_the_version_that_the_session_uses()
    {
        StoreOptions(opts => configure(opts, 1));
        var order = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            foreach (var data in new object[] { new OrderPlaced("blue", 1), new OrderChanged(7) })
            {
                var e = session.Events.BuildEvent(data);
                e.WithTag(new OrderTag(order));
                session.Events.Append(order, e);
            }

            await session.SaveChangesAsync();
        }

        await CatchUp();
        await Replace(opts => configure(opts, 2));
        await CatchUp();

        // The code of version 1 doesn't know that an order can change
        (await fetch()).ShouldBe(1);
        (await fetch(NewOrders)).ShouldBe(7);

        async Task<int> fetch(params ProjectionVersionSelector[] versions)
        {
            await using var session = theStore.LightweightSession(Reading(versions));
            var boundary = await session.Events.FetchForWritingByTags<TaggedOrder>(new EventTagQuery().Or(new OrderTag(order)));
            return boundary.Aggregate.Amount;
        }

        static void configure(StoreOptions opts, uint version)
        {
            opts.Events.RegisterTagType<OrderTag>("order");
            opts.Projections.CompositeProjectionFor("Orders", p =>
            {
                p.Version = version;
                if (version == 1)
                {
                    p.Add(new TaggedOrderProjection());
                    return;
                }

                p.Add(new TaggedOrderWithChangesProjection());
                p.KeepPriorVersion(1, prior => prior.Replace<TaggedOrderWithChangesProjection>(new TaggedOrderProjection()));
            });
        }
    }
}

public record OrderTag(Guid Value);

public class TaggedOrder
{
    public Guid Id { get; set; }
    public int Amount { get; set; }

    public void Apply(OrderPlaced e) => Amount = e.Amount;
}

public partial class TaggedOrderProjection: SingleStreamProjection<TaggedOrder, Guid>
{
    public TaggedOrderProjection() => Name = "TaggedOrder";
}

public partial class TaggedOrderWithChangesProjection: SingleStreamProjection<TaggedOrder, Guid>
{
    public TaggedOrderWithChangesProjection() => Name = "TaggedOrder";

    public void Apply(OrderChanged e, TaggedOrder order) => order.Amount = e.Amount;
}

public class OrderNote
{
    public Guid Id { get; set; }
    public string By { get; set; }
}

public class OrderNoteProjection: EventProjection
{
    private readonly string _by;

    public OrderNoteProjection(string by)
    {
        _by = by;
        Name = "OrderNote";
        RegisterPublishedType(typeof(OrderNote));
    }

    public override ValueTask ApplyAsync(IDocumentOperations operations, IEvent e, CancellationToken cancellation)
    {
        if (e.Data is OrderPlaced) operations.Store(new OrderNote { Id = e.StreamId, By = _by });
        return ValueTask.CompletedTask;
    }
}

public partial class Basket
{
    public Guid Id { get; set; }
    public int Amount { get; set; }

    public void Apply(OrderPlaced e) => Amount = e.Amount;
    public void Apply(OrderChanged e) => Amount = e.Amount;
}

public class Names
{
    public string Value => "from the container";
}

public class Remembered
{
    public Guid Id { get; set; }
    public int Seen { get; set; }
    public string Service { get; set; }
}

/// <summary>
///     Keeps something in memory, which a singleton has for as long as the application runs
/// </summary>
public partial class RememberingProjection: SingleStreamProjection<Remembered, Guid>
{
    private readonly Names _names;
    private int _seen;

    public RememberingProjection(Names names) => _names = names;

    public override Remembered Evolve(Remembered snapshot, Guid id, IEvent e) =>
        new() { Id = id, Seen = ++_seen, Service = _names.Value };
}
