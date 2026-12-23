using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Alba;
using IssueService.Controllers;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Marten.Storage;
using Marten.Testing.Harness;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Marten.AspNetCore.Testing;

// GH-6322: WriteLatest<T, TKey> and StreamAggregate<T, TKey> find the aggregate by any key FetchLatest<T, TKey> takes.

/// <summary>Through the IssueService app, as an endpoint would use them.</summary>
[Collection("integration")]
public class write_latest_by_natural_key_endpoints: IntegrationContext
{
    public write_latest_by_natural_key_endpoints(AppFixture fixture): base(fixture)
    {
    }

    private async Task<OrderNumber> placeAsync(params object[] more)
    {
        var number = new OrderNumber("ORD-" + Guid.NewGuid().ToString("N"));
        await using var session = Store.LightweightSession();
        session.Events.StartStream<KeyedOrder>(Guid.NewGuid(),
            [new KeyedOrderPlaced(number, "Keyed widget", 12.5m), .. more]);
        await session.SaveChangesAsync();
        return number;
    }

    [Theory]
    [InlineData("/keyed-order")]
    [InlineData("/document-session/keyed-order")]
    [InlineData("/minimal/keyed-order")]
    public async Task found_by_its_natural_key(string route)
    {
        var number = await placeAsync(new OrderShipped());

        var result = await Host.Scenario(s =>
        {
            s.Get.Url($"{route}/{number.Value}");
            s.StatusCodeShouldBe(200);
            s.ContentTypeShouldBe("application/json");
        });

        var order = result.ReadAsJson<KeyedOrder>();
        order.Number.ShouldBe(number);
        order.Description.ShouldBe("Keyed widget");
        order.Amount.ShouldBe(12.5m);
        order.Shipped.ShouldBeTrue();
    }

    [Theory]
    [InlineData("/keyed-order")]
    [InlineData("/document-session/keyed-order")]
    [InlineData("/minimal/keyed-order")]
    [InlineData("/minimal/keyed-order/{0}/no-etag")]
    public async Task an_unknown_key_is_a_404(string route)
    {
        await placeAsync();

        var url = route.Contains("{0}")
            ? string.Format(route, "ORD-NONE")
            : $"{route}/ORD-NONE";

        var result = await Host.Scenario(s =>
        {
            s.Get.Url(url);
            s.StatusCodeShouldBe(404);
        });

        result.ReadAsText().ShouldBeEmpty();
    }

    [Fact]
    public async Task stream_aggregate_by_key_emits_the_stream_version_as_its_etag_and_honors_if_none_match()
    {
        var number = await placeAsync(new OrderShipped());

        var first = await Host.Scenario(s =>
        {
            s.Get.Url($"/minimal/keyed-order/{number.Value}");
            s.StatusCodeShouldBe(200);
        });

        first.Context.Response.Headers["ETag"].ToString().ShouldBe("\"2\"");

        var second = await Host.Scenario(s =>
        {
            s.Get.Url($"/minimal/keyed-order/{number.Value}");
            s.WithRequestHeader("If-None-Match", "\"2\"");
            s.StatusCodeShouldBe(304);
        });

        second.Context.Response.Headers["ETag"].ToString().ShouldBe("\"2\"");
        second.ReadAsText().ShouldBeNullOrEmpty();
    }

    [Fact]
    public async Task stream_aggregate_by_key_can_opt_out_of_the_etag()
    {
        var number = await placeAsync();

        var result = await Host.Scenario(s =>
        {
            s.Get.Url($"/minimal/keyed-order/{number.Value}/no-etag");
            s.StatusCodeShouldBe(200);
        });

        result.Context.Response.Headers.ContainsKey("ETag").ShouldBeFalse();
        result.ReadAsJson<KeyedOrder>().Number.ShouldBe(number);
    }

    [Fact]
    public void stream_aggregate_by_key_advertises_produces_T_304_and_404_in_metadata()
    {
        var endpoint = Host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/minimal/keyed-order/{number}");

        var metadata = endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>();
        metadata.ShouldContain(m => m.StatusCode == 200 && m.Type == typeof(KeyedOrder));
        metadata.ShouldContain(m => m.StatusCode == 304);
        metadata.ShouldContain(m => m.StatusCode == 404);
    }
}

#region key shapes

public readonly record struct StreamingKey(string Value);

public readonly record struct StreamingIntKey(int Value);

public record StreamingClassKey(string Value);

public readonly record struct StreamingAggregateId(Guid Value);

public record StreamingKeyed(StreamingKey Key);

public record StreamingIntKeyed(StreamingIntKey Key);

public record StreamingClassKeyed(StreamingClassKey Key);

public record StreamingCodeAssigned(string Code);

public record StreamingBumped;

public class StreamingKeyedAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public StreamingKey Key { get; set; }

    public int Bumps { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingKeyed e) => Key = e.Key;

    public void Apply(StreamingBumped _) => Bumps++;
}

public class StreamingIntKeyedAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public StreamingIntKey Key { get; set; }

    public int Bumps { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingIntKeyed e) => Key = e.Key;

    public void Apply(StreamingBumped _) => Bumps++;
}

public class StreamingClassKeyedAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public StreamingClassKey Key { get; set; } = null!;

    public int Bumps { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingClassKeyed e) => Key = e.Key;

    public void Apply(StreamingBumped _) => Bumps++;
}

/// <summary>A primitive string natural key on a Guid-identity store (#5344).</summary>
public class StreamingCodedAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public string Code { get; set; } = string.Empty;

    public int Bumps { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingCodeAssigned e) => Code = e.Code;

    public void Apply(StreamingBumped _) => Bumps++;
}

/// <summary>The key declared <c>TKey?</c> on the aggregate, and fetched by <c>TKey</c>.</summary>
public class StreamingNullableKeyedAggregate
{
    public Guid Id { get; set; }

    [NaturalKey]
    public StreamingKey? Key { get; set; }

    public int Bumps { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingKeyed e) => Key = e.Key;

    public void Apply(StreamingBumped _) => Bumps++;
}

public class StreamingKeyOwner
{
    public Guid Id { get; set; }

    [NaturalKey]
    public StreamingKey Key { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingKeyed e) => Key = e.Key;
}

/// <summary>Found through <see cref="StreamingKeyOwner" />'s lookup.</summary>
public class StreamingMappedKeyAggregate
{
    public Guid Id { get; set; }

    [MappedNaturalKey<StreamingKeyOwner>]
    public StreamingKey Key { get; set; }

    public int Bumps { get; set; }

    public void Apply(StreamingKeyed e) => Key = e.Key;

    public void Apply(StreamingBumped _) => Bumps++;
}

public class StreamingKeyedAggregateAsString
{
    public string Id { get; set; } = string.Empty;

    [NaturalKey]
    public StreamingKey Key { get; set; }

    public int Bumps { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingKeyed e) => Key = e.Key;

    public void Apply(StreamingBumped _) => Bumps++;
}

/// <summary>A strong-typed aggregate id, found by its natural key.</summary>
public class StreamingKeyedStrongTypedAggregate: IRevisioned
{
    public int Version { get; set; }
    public StreamingAggregateId Id { get; set; }

    [NaturalKey]
    public StreamingKey Key { get; set; }

    public int Bumps { get; set; }

    [NaturalKeySource]
    public void Apply(StreamingKeyed e) => Key = e.Key;

    public void Apply(StreamingBumped _) => Bumps++;
}

/// <summary>No natural key: found by the strong-typed identifier wrapping its stream id (#5144).</summary>
public class StreamingStrongTypedAggregate: IRevisioned
{
    public int Version { get; set; }
    public StreamingAggregateId Id { get; set; }

    public bool Started { get; set; }
    public int Bumps { get; set; }

    public void Apply(StreamingKeyed _) => Started = true;

    public void Apply(StreamingBumped _) => Bumps++;
}

#endregion

public enum StreamingLifecycle
{
    Inline,
    Async,
    Live
}

/// <summary>
/// Every key shape FetchLatest&lt;T, TKey&gt; takes, for every lifecycle, through WriteLatest&lt;T, TKey&gt; and
/// StreamAggregate&lt;T, TKey&gt; against a query session and a document session.
/// </summary>
public abstract class write_latest_by_key_shape<T, TKey> where T : class where TKey : notnull
{
    private readonly string _schema;

    protected write_latest_by_key_shape(string schema)
    {
        _schema = schema;
    }

    protected virtual void configure(StoreOptions opts)
    {
    }

    protected virtual object newStreamId() => Guid.NewGuid();
    protected abstract TKey keyFor(object streamId);
    protected abstract TKey unknownKey();

    /// <summary>The event that starts the stream and gives it its key.</summary>
    protected abstract object keyed(TKey key);

    protected abstract TKey keyOf(T aggregate);
    protected abstract int bumpsOf(T aggregate);

    protected DocumentStore storeFor(StreamingLifecycle lifecycle, Action<StoreOptions>? more = null)
    {
        return DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = $"{_schema}_{lifecycle.ToString().ToLowerInvariant()}";
            configure(opts);
            more?.Invoke(opts);

            switch (lifecycle)
            {
                case StreamingLifecycle.Inline:
                    opts.Projections.Snapshot<T>(SnapshotLifecycle.Inline);
                    break;
                case StreamingLifecycle.Async:
                    // The daemon never runs, so the aggregate is always built from the events
                    opts.Projections.Snapshot<T>(SnapshotLifecycle.Async);
                    break;
                case StreamingLifecycle.Live:
                    opts.Projections.LiveStreamAggregation<T>();
                    break;
            }
        });
    }

    protected async Task<object> startAsync(IDocumentStore store, int bumps, string? tenant = null)
    {
        var streamId = newStreamId();
        var events = new object[bumps + 1];
        events[0] = keyed(keyFor(streamId));
        for (var i = 1; i <= bumps; i++) events[i] = new StreamingBumped();

        await using var session = tenant == null ? store.LightweightSession() : store.LightweightSession(tenant);
        if (streamId is Guid id) session.Events.StartStream<T>(id, events);
        else session.Events.StartStream<T>((string)streamId, events);
        await session.SaveChangesAsync();

        return streamId;
    }

    protected static async Task<(int status, string body, string etag)> writeLatestAsync(IQuerySession session,
        TKey key)
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        await session.Events.WriteLatest<T, TKey>(key, context);
        return await readAsync(context);
    }

    protected static async Task<(int status, string body, string etag)> streamAggregateAsync(IQuerySession session,
        TKey key, string? ifNoneMatch = null)
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        if (ifNoneMatch != null) context.Request.Headers["If-None-Match"] = ifNoneMatch;

        await new StreamAggregate<T, TKey>(session, key).ExecuteAsync(context);
        return await readAsync(context);
    }

    private static async Task<(int status, string body, string etag)> readAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, body, context.Response.Headers["ETag"].ToString());
    }

    protected void shouldBeTheAggregate(IDocumentStore store, string body, object streamId, int bumps)
    {
        var aggregate = store.Options.Serializer().FromJson<T>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body)));
        keyOf(aggregate).ShouldBe(keyFor(streamId));
        bumpsOf(aggregate).ShouldBe(bumps);
    }

    [Theory]
    [InlineData(StreamingLifecycle.Inline)]
    [InlineData(StreamingLifecycle.Async)]
    [InlineData(StreamingLifecycle.Live)]
    public async Task write_latest_by_key(StreamingLifecycle lifecycle)
    {
        using var store = storeFor(lifecycle);
        var streamId = await startAsync(store, 2);
        var other = await startAsync(store, 1);

        await using var query = store.QuerySession();
        var (status, body, _) = await writeLatestAsync(query, keyFor(streamId));
        status.ShouldBe(200);
        shouldBeTheAggregate(store, body, streamId, 2);

        await using var session = store.LightweightSession();
        (status, body, _) = await writeLatestAsync(session, keyFor(other));
        status.ShouldBe(200);
        shouldBeTheAggregate(store, body, other, 1);

        (status, body, _) = await writeLatestAsync(query, unknownKey());
        status.ShouldBe(404);
        body.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(StreamingLifecycle.Inline)]
    [InlineData(StreamingLifecycle.Async)]
    [InlineData(StreamingLifecycle.Live)]
    public async Task stream_aggregate_by_key(StreamingLifecycle lifecycle)
    {
        using var store = storeFor(lifecycle);
        var streamId = await startAsync(store, 2);

        await using var query = store.QuerySession();
        var (status, body, etag) = await streamAggregateAsync(query, keyFor(streamId));
        status.ShouldBe(200);
        etag.ShouldBe("\"3\"");
        shouldBeTheAggregate(store, body, streamId, 2);

        (status, body, etag) = await streamAggregateAsync(query, keyFor(streamId), "\"3\"");
        status.ShouldBe(304);
        etag.ShouldBe("\"3\"");
        body.ShouldBeEmpty();

        // A stale ETag gets the aggregate
        await using var session = store.LightweightSession();
        (status, body, _) = await streamAggregateAsync(session, keyFor(streamId), "\"2\"");
        status.ShouldBe(200);
        shouldBeTheAggregate(store, body, streamId, 2);

        (status, body, etag) = await streamAggregateAsync(query, unknownKey());
        status.ShouldBe(404);
        etag.ShouldBeEmpty();
        body.ShouldBeEmpty();
    }
}

public class write_latest_by_wrapped_string_key()
    : write_latest_by_key_shape<StreamingKeyedAggregate, StreamingKey>("gh6322_wrapped")
{
    protected override StreamingKey keyFor(object streamId) => new("K-" + streamId);
    protected override StreamingKey unknownKey() => new("K-NONE");
    protected override object keyed(StreamingKey key) => new StreamingKeyed(key);
    protected override StreamingKey keyOf(StreamingKeyedAggregate aggregate) => aggregate.Key;
    protected override int bumpsOf(StreamingKeyedAggregate aggregate) => aggregate.Bumps;

    [Fact]
    public async Task a_null_key_is_a_404()
    {
        using var store = storeFor(StreamingLifecycle.Inline);
        await startAsync(store, 0);

        await using var query = store.QuerySession();
        (await writeLatestAsync(query, default)).status.ShouldBe(404);
        (await streamAggregateAsync(query, default)).status.ShouldBe(404);
    }

    [Fact]
    public async Task an_archived_stream_is_a_404()
    {
        using var store = storeFor(StreamingLifecycle.Inline);
        var streamId = (Guid)await startAsync(store, 1);

        await using (var session = store.LightweightSession())
        {
            session.Events.ArchiveStream(streamId);
            await session.SaveChangesAsync();
        }

        await using var query = store.QuerySession();
        (await writeLatestAsync(query, keyFor(streamId))).status.ShouldBe(404);
        (await streamAggregateAsync(query, keyFor(streamId))).status.ShouldBe(404);
    }

    [Theory]
    [InlineData(StreamingLifecycle.Inline)]
    [InlineData(StreamingLifecycle.Async)]
    [InlineData(StreamingLifecycle.Live)]
    public async Task a_changed_key_finds_the_stream_by_its_new_key_only(StreamingLifecycle lifecycle)
    {
        using var store = storeFor(lifecycle);
        var streamId = (Guid)await startAsync(store, 0);
        var renamed = new StreamingKey("R-" + streamId);

        await using (var session = store.LightweightSession())
        {
            session.Events.Append(streamId, new StreamingKeyed(renamed), new StreamingBumped());
            await session.SaveChangesAsync();
        }

        await using var query = store.QuerySession();
        (await writeLatestAsync(query, keyFor(streamId))).status.ShouldBe(404);
        (await streamAggregateAsync(query, keyFor(streamId))).status.ShouldBe(404);

        var (status, body, _) = await writeLatestAsync(query, renamed);
        status.ShouldBe(200);
        var aggregate = store.Options.Serializer()
            .FromJson<StreamingKeyedAggregate>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body)));
        aggregate.Key.ShouldBe(renamed);
        aggregate.Bumps.ShouldBe(1);

        var (_, _, etag) = await streamAggregateAsync(query, renamed);
        etag.ShouldBe("\"3\"");
    }
}

public class write_latest_by_wrapped_int_key()
    : write_latest_by_key_shape<StreamingIntKeyedAggregate, StreamingIntKey>("gh6322_int")
{
    protected override StreamingIntKey keyFor(object streamId) => new((streamId.GetHashCode() & 0x3fffffff) + 1);
    protected override StreamingIntKey unknownKey() => new(-1);
    protected override object keyed(StreamingIntKey key) => new StreamingIntKeyed(key);
    protected override StreamingIntKey keyOf(StreamingIntKeyedAggregate aggregate) => aggregate.Key;
    protected override int bumpsOf(StreamingIntKeyedAggregate aggregate) => aggregate.Bumps;
}

public class write_latest_by_class_key()
    : write_latest_by_key_shape<StreamingClassKeyedAggregate, StreamingClassKey>("gh6322_class")
{
    protected override StreamingClassKey keyFor(object streamId) => new("C-" + streamId);
    protected override StreamingClassKey unknownKey() => new("C-NONE");
    protected override object keyed(StreamingClassKey key) => new StreamingClassKeyed(key);
    protected override StreamingClassKey keyOf(StreamingClassKeyedAggregate aggregate) => aggregate.Key;
    protected override int bumpsOf(StreamingClassKeyedAggregate aggregate) => aggregate.Bumps;
}

public class write_latest_by_primitive_string_key_on_guid_streams()
    : write_latest_by_key_shape<StreamingCodedAggregate, string>("gh6322_string_key")
{
    protected override string keyFor(object streamId) => "CODE-" + streamId;
    protected override string unknownKey() => "CODE-NONE";
    protected override object keyed(string key) => new StreamingCodeAssigned(key);
    protected override string keyOf(StreamingCodedAggregate aggregate) => aggregate.Code;
    protected override int bumpsOf(StreamingCodedAggregate aggregate) => aggregate.Bumps;
}

public class write_latest_by_nullable_key_member()
    : write_latest_by_key_shape<StreamingNullableKeyedAggregate, StreamingKey>("gh6322_nullable")
{
    protected override StreamingKey keyFor(object streamId) => new("K-" + streamId);
    protected override StreamingKey unknownKey() => new("K-NONE");
    protected override object keyed(StreamingKey key) => new StreamingKeyed(key);
    protected override StreamingKey keyOf(StreamingNullableKeyedAggregate aggregate) => aggregate.Key!.Value;
    protected override int bumpsOf(StreamingNullableKeyedAggregate aggregate) => aggregate.Bumps;
}

public class write_latest_by_mapped_key()
    : write_latest_by_key_shape<StreamingMappedKeyAggregate, StreamingKey>("gh6322_mapped")
{
    protected override void configure(StoreOptions opts) =>
        opts.Projections.Snapshot<StreamingKeyOwner>(SnapshotLifecycle.Inline);

    protected override StreamingKey keyFor(object streamId) => new("K-" + streamId);
    protected override StreamingKey unknownKey() => new("K-NONE");
    protected override object keyed(StreamingKey key) => new StreamingKeyed(key);
    protected override StreamingKey keyOf(StreamingMappedKeyAggregate aggregate) => aggregate.Key;
    protected override int bumpsOf(StreamingMappedKeyAggregate aggregate) => aggregate.Bumps;
}

public class write_latest_by_key_on_string_streams()
    : write_latest_by_key_shape<StreamingKeyedAggregateAsString, StreamingKey>("gh6322_string_streams")
{
    protected override void configure(StoreOptions opts) => opts.Events.StreamIdentity = StreamIdentity.AsString;
    protected override object newStreamId() => "stream-" + Guid.NewGuid().ToString("N");
    protected override StreamingKey keyFor(object streamId) => new("K-" + streamId);
    protected override StreamingKey unknownKey() => new("K-NONE");
    protected override object keyed(StreamingKey key) => new StreamingKeyed(key);
    protected override StreamingKey keyOf(StreamingKeyedAggregateAsString aggregate) => aggregate.Key;
    protected override int bumpsOf(StreamingKeyedAggregateAsString aggregate) => aggregate.Bumps;
}

public class write_latest_by_key_of_a_strong_typed_aggregate()
    : write_latest_by_key_shape<StreamingKeyedStrongTypedAggregate, StreamingKey>("gh6322_strong_typed_aggregate")
{
    protected override void configure(StoreOptions opts) => opts.RegisterValueType<StreamingAggregateId>();
    protected override StreamingKey keyFor(object streamId) => new("K-" + streamId);
    protected override StreamingKey unknownKey() => new("K-NONE");
    protected override object keyed(StreamingKey key) => new StreamingKeyed(key);
    protected override StreamingKey keyOf(StreamingKeyedStrongTypedAggregate aggregate) => aggregate.Key;
    protected override int bumpsOf(StreamingKeyedStrongTypedAggregate aggregate) => aggregate.Bumps;
}

/// <summary>No natural key: the strong-typed identifier is the stream id, wrapped (#5144).</summary>
public class write_latest_by_strong_typed_identifier()
    : write_latest_by_key_shape<StreamingStrongTypedAggregate, StreamingAggregateId>("gh6322_strong_typed_id")
{
    protected override void configure(StoreOptions opts) => opts.RegisterValueType<StreamingAggregateId>();
    protected override StreamingAggregateId keyFor(object streamId) => new((Guid)streamId);
    protected override StreamingAggregateId unknownKey() => new(Guid.NewGuid());
    protected override object keyed(StreamingAggregateId key) => new StreamingKeyed(new StreamingKey("unused"));
    protected override StreamingAggregateId keyOf(StreamingStrongTypedAggregate aggregate) => aggregate.Id;
    protected override int bumpsOf(StreamingStrongTypedAggregate aggregate) => aggregate.Bumps;
}

public class write_latest_by_key_with_conjoined_tenancy()
    : write_latest_by_key_shape<StreamingKeyedAggregate, StreamingKey>("gh6322_conjoined")
{
    protected override void configure(StoreOptions opts)
    {
        opts.Policies.AllDocumentsAreMultiTenanted();
        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
    }

    protected override StreamingKey keyFor(object streamId) => new("K-" + streamId);
    protected override StreamingKey unknownKey() => new("K-NONE");
    protected override object keyed(StreamingKey key) => new StreamingKeyed(key);
    protected override StreamingKey keyOf(StreamingKeyedAggregate aggregate) => aggregate.Key;
    protected override int bumpsOf(StreamingKeyedAggregate aggregate) => aggregate.Bumps;

    [Theory]
    [InlineData(StreamingLifecycle.Inline)]
    [InlineData(StreamingLifecycle.Async)]
    [InlineData(StreamingLifecycle.Live)]
    public async Task found_only_in_its_own_tenant(StreamingLifecycle lifecycle)
    {
        using var store = storeFor(lifecycle);
        var streamId = await startAsync(store, 1, "tenant-a");

        await using var tenantA = store.QuerySession("tenant-a");
        var (status, body, _) = await writeLatestAsync(tenantA, keyFor(streamId));
        status.ShouldBe(200);
        shouldBeTheAggregate(store, body, streamId, 1);
        (await streamAggregateAsync(tenantA, keyFor(streamId))).status.ShouldBe(200);

        await using var tenantB = store.QuerySession("tenant-b");
        (await writeLatestAsync(tenantB, keyFor(streamId))).status.ShouldBe(404);
        (await streamAggregateAsync(tenantB, keyFor(streamId))).status.ShouldBe(404);
    }
}
