using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Services;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: KeepPriorVersion() without a number on a composite, one line for all members that never has to change
/// </summary>
public class keeping_whichever_version_of_a_composite_is_served: CompositeContext
{
    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();
    private int _release;

    private async Task deploy(uint version, Action<CompositeProjection> configure = null)
    {
        _release++;
        await theStore.DisposeAsync();
        NextRelease(opts => configured(opts, version, configure));
    }

    private void configured(StoreOptions opts, uint version, Action<CompositeProjection> configure = null)
    {
        opts.Projections.ReleaseName = $"2026.{_release}";
        Orders(opts, "release " + version, version, p =>
        {
            configure?.Invoke(p);
            p.KeepPriorVersion();
        });
    }

    private void firstRelease(Action<CompositeProjection> configure = null) =>
        StoreOptions(opts => configured(opts, 1, configure));

    private async Task shouldRead(Guid order, string release, params ProjectionVersionSelector[] versions)
    {
        var (first, detail, total) = await Read(order, "blue", null, versions);
        new[] { first.By, detail.By, detail.OrderBy, total.By, total.DetailBy }.ShouldAllBe(x => x == release);
    }

    [Fact]
    public async Task three_versions_with_the_same_line()
    {
        firstRelease();
        await Place(_first, "blue", 1);
        await CatchUp();
        await shouldRead(_first, "release 1");

        await deploy(2);
        await shouldRead(_first, "release 1");
        await Should.ThrowAsync<ProjectionVersionNotReadyException>(() => Read(_first, "blue", null, NewOrders));

        await CatchUp();
        await Until(theStore, "Orders", 2, ProjectionRolloutState.Promoted);
        await shouldRead(_first, "release 1");
        await shouldRead(_first, "release 2", NewOrders);

        // Every member goes over in the release after that, whatever is in it
        await deploy(2);
        await shouldRead(_first, "release 2");
        theStore.Options.Projections.AllShards().Select(x => x.Name.Identity).ShouldBe(["Orders:V2:All"]);
        await Place(_second, "blue", 2);
        await CatchUp();
        (await Read(_second, "blue")).Total.Orders.Count.ShouldBe(2);
        (await List($"select count(*) from {SchemaName}.mt_doc_orderdetail")).ShouldBe(["1"]);

        // It keeps version 2 now
        await deploy(3);
        await shouldRead(_second, "release 2");
        await CatchUp();
        await deploy(3);
        await shouldRead(_second, "release 3");
        (await Read(_second, "blue")).Total.Orders.Count.ShouldBe(2);
    }

    // The code is the same everywhere. What differs is which version an environment got to
    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task one_release_for_environments_that_serve_another_version(uint served)
    {
        StoreOptions(opts => Orders(opts, "release " + served, served));
        await Place(_first, "blue", 1);
        await CatchUp();

        await deploy(3);
        await shouldRead(_first, "release " + served);
        await CatchUp();
        await shouldRead(_first, "release 3", NewOrders);
        await deploy(3);
        await shouldRead(_first, "release 3");
    }

    [Fact]
    public async Task an_environment_without_anything_in_it()
    {
        StoreOptions(opts => configured(opts, 3));
        await Place(_first, "blue", 1);
        await CatchUp();

        await shouldRead(_first, "release 3");
        (await List($"select tablename from pg_tables where schemaname = '{SchemaName}' and tablename like 'mt_doc_order%' order by 1"))
            .ShouldBe(["mt_doc_order_3", "mt_doc_orderdetail_3"]);
    }

    // Version 2 got a member, and version 3 lost one that version 2 still had
    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task one_release_for_environments_with_other_members(uint served)
    {
        StoreOptions(opts => Orders(opts, "release " + served, served, p =>
        {
            p.Add(new OrderNoteProjection("release " + served));
            if (served == 2) p.Add(new OrderCountProjection("release 2"));
        }));
        await Place(_first, "blue", 1);
        await CatchUp();

        void third(CompositeProjection p)
        {
            p.Add(new OrderCountProjection("release 3"));
            p.UpToVersion(1, prior => prior.Without<OrderCountProjection>());
            p.UpToVersion(2, prior => prior.Add(new OrderNoteProjection("release 3")));
        }

        await deploy(3, third);
        await Place(_second, "green", 2);
        await CatchUp();
        await shouldRead(_first, "release " + served);
        await shouldRead(_first, "release 3", NewOrders);
        (await Progress()).Count(x => x.StartsWith("OrderNote:")).ShouldBe(1);
        (await List($"select count(*) from {SchemaName}.mt_doc_ordernote")).ShouldBe(["2"]);
        (await List($"select tablename from pg_tables where schemaname = '{SchemaName}' and tablename like 'mt_doc_ordercount%' order by 1"))
            .ShouldBe(served == 2 ? ["mt_doc_ordercount_2", "mt_doc_ordercount_3"] : ["mt_doc_ordercount_3"]);

        // It stays there for as long as another environment needs it, and does nothing here
        await deploy(3, third);
        await shouldRead(_first, "release 3");
        await Place(Guid.NewGuid(), "red", 3);
        await CatchUp();
        (await List($"select count(*) from {SchemaName}.mt_doc_ordernote")).ShouldBe(["2"]);
    }

    [Fact]
    public async Task a_member_that_is_new_has_to_be_mentioned()
    {
        firstRelease();
        await Place(_first, "blue", 1);
        await CatchUp();

        await deploy(2, p => p.Add(new OrderCountProjection("release 2")));
        var e = await Should.ThrowAsync<PriorProjectionMembersException>(CatchUp);
        e.Message.ShouldContain("UpToVersion(1, prior => prior.Without<OrderCountProjection>())");

        // Nothing was lost by trying
        await deploy(2, p =>
        {
            p.Add(new OrderCountProjection("release 2"));
            p.UpToVersion(1, prior => prior.Without<OrderCountProjection>());
        });
        await CatchUp();
        await shouldRead(_first, "release 1");
        await shouldRead(_first, "release 2", NewOrders);
    }

    // It would work until the version is raised, and then only fail where there is a version to keep: not on the machine of
    // the developer, and for the first time in an environment that matters
    [Fact]
    public async Task what_both_versions_would_write_is_refused_before_there_are_two()
    {
        Should.Throw<InvalidProjectionException>(() => firstRelease(p => p.Add(new OrderNoteProjection("release 1"))))
            .Message.ShouldContain("Give it a table for each version with VersionDocument<OrderNote>(2)");
        Should.Throw<InvalidProjectionException>(() => StoreOptions(opts =>
                configured(opts, 2, p => p.Add(new members_that_differ_between_two_versions.SilentProjection()))))
            .Message.ShouldContain("use UpToVersion(1, prior => prior.Replace<...>(...))");

        // A name that has the version in it is not enough: the prior version has the name that is in the code too
        void amounts(StoreOptions opts, bool saysWhatItWas) => configured(opts, 2, p =>
        {
            p.Add(new OrderAmounts("order_amounts_2"));
            if (saysWhatItWas) p.UpToVersion(1, prior => prior.Replace<OrderAmounts>(new OrderAmounts("order_amounts_1")));
        });
        Should.Throw<InvalidProjectionException>(() => StoreOptions(opts => amounts(opts, false)))
            .Message.ShouldContain("Give the table another name in version 2, and use UpToVersion(1, prior => prior.Replace<...>(...))");
        Should.NotThrow(() => StoreOptions(opts => amounts(opts, true)));

        // From the next version on, so nothing changes about this one
        void withNotes(CompositeProjection p, string release)
        {
            p.Add(new OrderNoteProjection(release));
            p.VersionDocument<OrderNote>(2);
        }

        firstRelease(p => withNotes(p, "release 1"));
        await Place(_first, "blue", 1);
        await CatchUp();
        (await List($"select data ->> 'By' from {SchemaName}.mt_doc_ordernote")).ShouldBe(["release 1"]);

        await deploy(2, p => withNotes(p, "release 2"));
        await CatchUp();
        (await List($"select data ->> 'By' from {SchemaName}.mt_doc_ordernote")).ShouldBe(["release 1"]);
        (await List($"select data ->> 'By' from {SchemaName}.mt_doc_ordernote_2")).ShouldBe(["release 2"]);
    }

    // The prior version is made when the store is, and by then the container is there
    [Fact]
    public async Task a_member_from_the_container_is_not_shared()
    {
        StoreOptions(opts => { });

        ServiceProvider application(uint version) => new ServiceCollection()
            .AddLogging()
            .AddSingleton<Names>()
            .AddSingleton<RememberingProjection>()
            .AddMarten(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.DatabaseSchemaName = SchemaName;
                opts.DisableNpgsqlLogging = true;
                opts.AutoCreateSchemaObjects = JasperFx.AutoCreate.All;
                opts.Projections.CompositeProjectionFor("Remembering", p =>
                {
                    p.Version = version;
                    p.AddProjectionWithServices<RememberingProjection>(ServiceLifetime.Singleton);
                    p.KeepPriorVersion();
                });
            }).Services.BuildServiceProvider();

        await using (var one = application(1))
        {
            var store = one.GetRequiredService<IDocumentStore>();
            await using var session = store.LightweightSession();
            session.Events.StartStream(_first, new OrderPlaced("blue", 1));
            await session.SaveChangesAsync();
            using var daemon = await store.BuildProjectionDaemonAsync();
            await daemon.CatchUpAsync(CancellationToken.None);
        }

        await using var two = application(2);
        var next = two.GetRequiredService<IDocumentStore>();
        await using (var session = next.LightweightSession())
        {
            session.Events.Append(_first, new OrderChanged(2), new OrderChanged(3));
            await session.SaveChangesAsync();
        }

        using (var daemon = await next.BuildProjectionDaemonAsync()) await daemon.CatchUpAsync(CancellationToken.None);

        await using var served = next.QuerySession();
        await using var built = next.QuerySession(Reading(ProjectionVersionSelector.New("Remembering")));

        // This instance saw what came after version 1, and that of the new version saw everything
        (await served.LoadAsync<Remembered>(_first)).Seen.ShouldBe(2);
        (await built.LoadAsync<Remembered>(_first)).Seen.ShouldBe(3);
        (await built.LoadAsync<Remembered>(_first)).Service.ShouldBe("from the container");
    }
}
