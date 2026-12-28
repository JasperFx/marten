using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Alba;
using IssueService.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Marten.AspNetCore.Testing;

/// <summary>
/// Alba-based tests for <see cref="StreamEventState"/> and <see cref="StreamEvents"/> executing
/// against plain Minimal API endpoints (no Wolverine required).
/// </summary>
[Collection("integration")]
public class stream_event_result_types_tests: IntegrationContext
{
    private readonly IAlbaHost theHost;

    public stream_event_result_types_tests(AppFixture fixture): base(fixture)
    {
        theHost = fixture.Host;
    }

    private async Task<Guid> anOrderStream(params object[] events)
    {
        var orderId = Guid.NewGuid();
        var store = theHost.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        session.Events.StartStream<Order>(orderId, events);
        await session.SaveChangesAsync();

        return orderId;
    }

    // ───────────────────────── StreamEventState ─────────────────────────

    [Fact]
    public async Task stream_event_state_returns_metadata_for_an_existing_stream()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m), new OrderShipped());

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/state");
            s.StatusCodeShouldBe(200);
            s.ContentTypeShouldBe("application/json");
        });

        var state = result.ReadAsJson<JasperFx.Events.AspNetCore.StreamStateResponse>();
        state.ShouldNotBeNull();
        state.Id.ShouldBe(orderId);
        state.Version.ShouldBe(2);
        state.IsArchived.ShouldBeFalse();
        state.Created.ShouldBeGreaterThan(DateTimeOffset.MinValue);
    }

    [Fact]
    public async Task stream_event_state_serializes_the_aggregate_type_as_a_name()
    {
        // StreamState.AggregateType is a System.Type, which System.Text.Json flatly refuses to
        // serialize. StreamStateResponse projects it to a simple name instead.
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m));

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/state");
            s.StatusCodeShouldBe(200);
        });

        var state = result.ReadAsJson<JasperFx.Events.AspNetCore.StreamStateResponse>();
        state.AggregateTypeName.ShouldBe(nameof(Order));
    }

    [Fact]
    public async Task stream_event_state_sets_content_length()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m));

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/state");
            s.StatusCodeShouldBe(200);
        });

        result.Context.Response.ContentLength.HasValue.ShouldBeTrue();
    }

    // ───────────────────────── StreamEvents ─────────────────────────

    [Fact]
    public async Task stream_events_returns_the_raw_events_as_a_json_array()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m), new OrderShipped());

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/events");
            s.StatusCodeShouldBe(200);
            s.ContentTypeShouldBe("application/json");
        });

        var events = result.ReadAsJson<List<JasperFx.Events.AspNetCore.EventResponse>>();
        events.Count.ShouldBe(2);

        events[0].Version.ShouldBe(1);
        events[0].StreamId.ShouldBe(orderId);
        events[0].EventTypeName.ShouldNotBeNullOrEmpty();
        events[0].Timestamp.ShouldBeGreaterThan(DateTimeOffset.MinValue);

        events[1].Version.ShouldBe(2);
        events[1].EventTypeName.ShouldNotBe(events[0].EventTypeName);
    }

    [Fact]
    public async Task stream_events_honors_a_version_cap_through_the_plan_constructor()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m), new OrderShipped());

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/events/upto/1");
            s.StatusCodeShouldBe(200);
        });

        var events = result.ReadAsJson<List<JasperFx.Events.AspNetCore.EventResponse>>();
        events.Count.ShouldBe(1);
        events[0].Version.ShouldBe(1);
    }

    [Fact]
    public async Task stream_events_can_opt_into_an_empty_array_instead_of_404()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m));

        // fromVersion past the end of the stream — expected when paging forward, so this
        // endpoint sets OnEmptyStatus to 200 rather than reporting the order as missing.
        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/events/from/99");
            s.StatusCodeShouldBe(200);
            s.ContentTypeShouldBe("application/json");
        });

        result.ReadAsJson<List<JasperFx.Events.AspNetCore.EventResponse>>().ShouldBeEmpty();
    }

    [Fact]
    public async Task stream_events_sets_content_length()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m));

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/events");
            s.StatusCodeShouldBe(200);
        });

        result.Context.Response.ContentLength.HasValue.ShouldBeTrue();
    }

    // ───────────────────────── The shared response records (JasperFx 3.42) ─────────────────────────

    // jasperfx#1535: StreamEventState and StreamEvents write JasperFx.Events.AspNetCore's StreamStateResponse and
    // EventResponse, which Polecat and Fisher write too. Marten's own copies are obsolete, and the wire is the same:
    // the body is byte for byte what the obsolete record serializes to through the store's serializer.

    [Fact]
    public async Task stream_event_state_writes_the_same_json_as_the_obsolete_marten_record()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m), new OrderShipped());

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/state");
            s.StatusCodeShouldBe(200);
        });

        var store = theHost.Services.GetRequiredService<IDocumentStore>();
        await using var query = store.QuerySession();
        var state = await query.Events.FetchStreamStateAsync(orderId);

#pragma warning disable CS0618 // the obsolete record is the point of the comparison
        var legacy = serialize(store, StreamStateResponse.From(state!));
#pragma warning restore CS0618

        result.ReadAsText().ShouldBe(legacy);
        serialize(store, JasperFx.Events.AspNetCore.StreamStateResponse.From(state!)).ShouldBe(legacy);
    }

    [Fact]
    public async Task stream_events_writes_the_same_json_as_the_obsolete_marten_record()
    {
        var orderId = await anOrderStream(new OrderPlaced("Widget", 99.95m), new OrderShipped());

        var result = await theHost.Scenario(s =>
        {
            s.Get.Url($"/minimal/order/{orderId}/events");
            s.StatusCodeShouldBe(200);
        });

        var store = theHost.Services.GetRequiredService<IDocumentStore>();
        await using var query = store.QuerySession();
        var events = await query.Events.FetchStreamAsync(orderId);

#pragma warning disable CS0618 // the obsolete record is the point of the comparison
        var legacy = serialize(store, EventResponse.From(events));
#pragma warning restore CS0618

        result.ReadAsText().ShouldBe(legacy);
        serialize(store, JasperFx.Events.AspNetCore.EventResponse.From(events)).ShouldBe(legacy);
    }

    // The same call the endpoints make
    private static string serialize(IDocumentStore store, object value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        store.Options.Serializer().WriteTo(buffer, value);
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // ───────────────────────── OpenAPI metadata ─────────────────────────

    [Fact]
    public void stream_event_state_endpoint_advertises_produces_response_and_404()
    {
        var metadata = EndpointMetadataFor("GET", "/minimal/order/{id:guid}/state");

        metadata.OfType<IProducesResponseTypeMetadata>()
            .ShouldContain(m => m.StatusCode == 200 && m.Type == typeof(JasperFx.Events.AspNetCore.StreamStateResponse));
        metadata.OfType<IProducesResponseTypeMetadata>()
            .ShouldContain(m => m.StatusCode == 404);
    }

    [Fact]
    public void stream_events_endpoint_advertises_produces_array_and_404()
    {
        var metadata = EndpointMetadataFor("GET", "/minimal/order/{id:guid}/events");

        metadata.OfType<IProducesResponseTypeMetadata>()
            .ShouldContain(m => m.StatusCode == 200 && m.Type == typeof(JasperFx.Events.AspNetCore.EventResponse[]));
        metadata.OfType<IProducesResponseTypeMetadata>()
            .ShouldContain(m => m.StatusCode == 404);
    }

    private EndpointMetadataCollection EndpointMetadataFor(string method, string pattern)
    {
        var endpoint = theHost.Services.GetServices<EndpointDataSource>()
            .SelectMany(x => x.Endpoints)
            .OfType<RouteEndpoint>()
            .FirstOrDefault(x =>
                x.RoutePattern.RawText == pattern &&
                x.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));

        endpoint.ShouldNotBeNull($"No endpoint found for {method} {pattern}");
        return endpoint.Metadata;
    }
}
