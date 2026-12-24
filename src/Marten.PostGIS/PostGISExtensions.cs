using System.Linq.Expressions;
using System.Reflection;
using System.Data.Common;
using JasperFx.Core.Reflection;
using Marten.Internal.Sessions;
using NetTopologySuite.Geometries;
using Npgsql;
using Npgsql.NetTopologySuite;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.PostGIS;

public static class PostGISExtensions
{
    /// <summary>
    /// Enable PostGIS support for this Marten store. This registers the PostgreSQL
    /// "postgis" extension and configures Npgsql to handle NTS spatial types on all
    /// data sources, including tenant databases.
    /// </summary>
    public static StoreOptions UsePostGIS(this StoreOptions opts)
    {
        opts.ConfigureNpgsqlDataSourceBuilder(b => b.UseNetTopologySuite());
        opts.Storage.ExtendedSchemaObjects.Add(new Extension("postgis"));

        // Register NTS GeoJSON converters with the Newtonsoft.Json serializer
        // so that NTS types (Point, Polygon, etc.) are properly serialized/deserialized
        // in Marten's JSONB document storage
        var serializer = new Marten.Services.JsonNetSerializer();
        serializer.Configure(s =>
        {
            var geoJsonSerializer = NetTopologySuite.IO.GeoJsonSerializer.Create(
                s, new GeometryFactory(new PrecisionModel(), 4326));
            foreach (var converter in geoJsonSerializer.Converters)
            {
                s.Converters.Add(converter);
            }
        });
        opts.Serializer(serializer);

        return opts;
    }

    /// <summary>
    /// Find the nearest documents to a point, ordered by distance.
    /// Uses PostGIS ST_Distance for ordering.
    /// </summary>
    public static async Task<IReadOnlyList<T>> NearestToAsync<T>(
        this IQuerySession session,
        Expression<Func<T, object?>> spatialProperty,
        Point point,
        int limit = 10,
        SpatialType spatialType = SpatialType.Geography) where T : class
    {
        var store = (DocumentStore)session.DocumentStore;
        var tableName = session.Schema.For<T>();
        var member = GetMemberInfo(spatialProperty);
        var jsonPath = member.Name;
        var pgType = spatialType == SpatialType.Geography ? "geography" : "geometry";

        // Use the <-> KNN operator for index-accelerated nearest neighbor
        var sql = $"SELECT d.data FROM {tableName} d " +
                  $"WHERE d.data->>'{jsonPath}' IS NOT NULL " +
                  $"ORDER BY ST_GeomFromGeoJSON(d.data->'{jsonPath}')::{ pgType} <-> $1 " +
                  $"LIMIT $2";

        return await ExecuteSpatialQuery<T>(session, store, sql, point, limit);
    }

    /// <summary>
    /// Find all documents whose spatial property is within a given distance of a point.
    /// Uses PostGIS ST_DWithin for index-accelerated distance filtering.
    /// </summary>
    public static async Task<IReadOnlyList<T>> WithinDistanceAsync<T>(
        this IQuerySession session,
        Expression<Func<T, object?>> spatialProperty,
        Point point,
        double distanceMeters,
        SpatialType spatialType = SpatialType.Geography) where T : class
    {
        var store = (DocumentStore)session.DocumentStore;
        var tableName = session.Schema.For<T>();
        var member = GetMemberInfo(spatialProperty);
        var jsonPath = member.Name;
        var pgType = spatialType == SpatialType.Geography ? "geography" : "geometry";

        var sql = $"SELECT d.data FROM {tableName} d " +
                  $"WHERE ST_DWithin(" +
                  $"ST_GeomFromGeoJSON(d.data->'{jsonPath}')::{pgType}, " +
                  $"$1, $2)";

        await using var conn = await openConnectionAsync(session).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.Add(new NpgsqlParameter { Value = point, NpgsqlDbType = NpgsqlDbType.Geometry });
        cmd.Parameters.Add(new NpgsqlParameter { Value = distanceMeters });

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        return await readDocumentsAsync<T>(reader, store.Serializer).ConfigureAwait(false);
    }

    /// <summary>
    /// Find all documents whose spatial property contains the given geometry.
    /// Uses PostGIS ST_Contains.
    /// </summary>
    public static async Task<IReadOnlyList<T>> ContainingAsync<T>(
        this IQuerySession session,
        Expression<Func<T, object?>> spatialProperty,
        Geometry geometry,
        SpatialType spatialType = SpatialType.Geography) where T : class
    {
        var store = (DocumentStore)session.DocumentStore;
        var tableName = session.Schema.For<T>();
        var member = GetMemberInfo(spatialProperty);
        var jsonPath = member.Name;
        var pgType = spatialType == SpatialType.Geography ? "geography" : "geometry";

        var sql = $"SELECT d.data FROM {tableName} d " +
                  $"WHERE ST_Contains(" +
                  $"ST_GeomFromGeoJSON(d.data->'{jsonPath}')::{pgType}, " +
                  $"$1)";

        await using var conn = await openConnectionAsync(session).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.Add(new NpgsqlParameter { Value = geometry, NpgsqlDbType = NpgsqlDbType.Geometry });

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        return await readDocumentsAsync<T>(reader, store.Serializer).ConfigureAwait(false);
    }

    /// <summary>
    /// Find all documents whose spatial property intersects the given geometry.
    /// Uses PostGIS ST_Intersects.
    /// </summary>
    public static async Task<IReadOnlyList<T>> IntersectingAsync<T>(
        this IQuerySession session,
        Expression<Func<T, object?>> spatialProperty,
        Geometry geometry,
        SpatialType spatialType = SpatialType.Geography) where T : class
    {
        var store = (DocumentStore)session.DocumentStore;
        var tableName = session.Schema.For<T>();
        var member = GetMemberInfo(spatialProperty);
        var jsonPath = member.Name;
        var pgType = spatialType == SpatialType.Geography ? "geography" : "geometry";

        var sql = $"SELECT d.data FROM {tableName} d " +
                  $"WHERE ST_Intersects(" +
                  $"ST_GeomFromGeoJSON(d.data->'{jsonPath}')::{pgType}, " +
                  $"$1)";

        await using var conn = await openConnectionAsync(session).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.Add(new NpgsqlParameter { Value = geometry, NpgsqlDbType = NpgsqlDbType.Geometry });

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        return await readDocumentsAsync<T>(reader, store.Serializer).ConfigureAwait(false);
    }

    #region Private helpers

    /// <summary>
    ///     marten#6420: the queries run on a connection of their own, where nothing checks that the projection versions
    ///     the session asked for can be read already.
    /// </summary>
    private static async Task<NpgsqlConnection> openConnectionAsync(IQuerySession session)
    {
        var querySession = session.As<QuerySession>();
        await querySession.AssertProjectionVersionsAreReadyAsync(CancellationToken.None).ConfigureAwait(false);

        var conn = querySession.Database.CreateConnection();
        try
        {
            await conn.OpenAsync().ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    ///     #5731: every spatial query used to read the jsonb column as a .NET string, encode that back
    ///     to UTF-8 and wrap the bytes in a <see cref="MemoryStream" /> for the serializer — two whole
    ///     copies of each document before deserialization started. The serializer reads the column
    ///     itself, the same way Marten's own document selectors do.
    /// </summary>
    private static async Task<IReadOnlyList<T>> readDocumentsAsync<T>(DbDataReader reader, ISerializer serializer)
        where T : class
    {
        var results = new List<T>();

        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            var doc = await serializer.FromJsonAsync<T>(reader, 0).ConfigureAwait(false);
            if (doc != null) results.Add(doc);
        }

        return results;
    }

    private static async Task<IReadOnlyList<T>> ExecuteSpatialQuery<T>(
        IQuerySession session, DocumentStore store, string sql,
        Point point, int limit) where T : class
    {
        await using var conn = await openConnectionAsync(session).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.Add(new NpgsqlParameter { Value = point, NpgsqlDbType = NpgsqlDbType.Geometry });
        cmd.Parameters.Add(new NpgsqlParameter { Value = limit });

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        return await readDocumentsAsync<T>(reader, store.Serializer).ConfigureAwait(false);
    }

    private static MemberInfo GetMemberInfo<T>(Expression<Func<T, object?>> expression)
    {
        var body = expression.Body;
        if (body is UnaryExpression { NodeType: ExpressionType.Convert } unary)
            body = unary.Operand;

        return body switch
        {
            MemberExpression memberExpr => memberExpr.Member,
            _ => throw new ArgumentException("Expression must be a simple property or field access")
        };
    }

    #endregion
}
