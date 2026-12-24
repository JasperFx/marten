using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events.Aggregation;
using Marten.Exceptions;
using Marten.Services;
using Marten.Testing.Harness;
using NetTopologySuite.Geometries;
using Shouldly;
using Xunit;

namespace Marten.PostGIS.Tests;

/// <summary>
///     marten#6420: the spatial queries write their own SQL and use a connection of their own, and read the version of a
///     projection that the session reads
/// </summary>
public class spatial_queries_with_two_projection_versions
{
    private static readonly GeometryFactory Wgs84 = new(new PrecisionModel(), 4326);
    private static readonly Point Here = Wgs84.CreatePoint(new Coordinate(-122.33, 47.61));

    private static readonly Polygon Around = Wgs84.CreatePolygon([
        new Coordinate(-123, 47), new Coordinate(-122, 47), new Coordinate(-122, 48), new Coordinate(-123, 48),
        new Coordinate(-123, 47)
    ]);

    public static TheoryData<string> Queries() => new(theQueries.Keys);

    private static readonly Dictionary<string, Func<IQuerySession, Task<IReadOnlyList<Depot>>>> theQueries = new()
    {
        ["NearestTo"] = s => s.NearestToAsync<Depot>(x => x.Location, Here),
        ["WithinDistance"] = s => s.WithinDistanceAsync<Depot>(x => x.Location, Here, 1000),
        ["Containing"] = s => s.ContainingAsync<Depot>(x => x.Area, Here, SpatialType.Geometry),
        ["Intersecting"] = s => s.IntersectingAsync<Depot>(x => x.Location, Around, SpatialType.Geometry)
    };

    private static DocumentStore storeFor(DepotProjection projection) => DocumentStore.For(opts =>
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = "postgis_two_versions";
        opts.AutoCreateSchemaObjects = AutoCreate.All;
        opts.UsePostGIS();
        opts.Projections.Add(projection, ProjectionLifecycle.Async);
    });

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task a_query_reads_the_version_of_the_session(string query)
    {
        var token = TestContext.Current.CancellationToken;
        await using (var release1 = storeFor(new DepotProjection("release 1", 1)))
        {
            await release1.Advanced.Clean.CompletelyRemoveAllAsync(token);
            await using var session = release1.LightweightSession();
            session.Events.StartStream(Guid.NewGuid(), new DepotOpened());
            await session.SaveChangesAsync(token);
            await catchUp(release1);
        }

        await using var store = storeFor(new DepotProjection("release 2", 2, 1));

        (await read(store, query)).ShouldBe("release 1");
        await Should.ThrowAsync<ProjectionVersionNotReadyException>(() =>
            read(store, query, ProjectionVersionSelector.New("Depot")));

        await catchUp(store);

        (await read(store, query)).ShouldBe("release 1");
        (await read(store, query, ProjectionVersionSelector.New("Depot"))).ShouldBe("release 2");
    }

    private static async Task catchUp(DocumentStore store)
    {
        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.CatchUpAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<string> read(DocumentStore store, string query,
        params ProjectionVersionSelector[] versions)
    {
        var options = new SessionOptions();
        foreach (var version in versions) options.ProjectionVersions.Add(version);
        await using var session = store.QuerySession(options);
        return (await theQueries[query](session)).ShouldHaveSingleItem().WrittenBy;
    }

    public record DepotOpened;

    public class Depot
    {
        public Guid Id { get; set; }
        public Point? Location { get; set; }
        public Polygon? Area { get; set; }
        public string WrittenBy { get; set; } = "";
    }

    public class DepotProjection: SingleStreamProjection<Depot, Guid>
    {
        private readonly string _release;

        public DepotProjection(string release, uint version, uint? priorVersion = null)
        {
            _release = release;
            Name = "Depot";
            Version = version;
            if (priorVersion is { } prior) KeepPriorVersion(prior);
        }

        public override Depot? Evolve(Depot? snapshot, Guid id, IEvent e) => new()
        {
            Id = id, Location = Here, Area = Around, WrittenBy = _release
        };
    }
}
