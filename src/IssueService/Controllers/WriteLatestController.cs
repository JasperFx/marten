using System;
using System.Threading.Tasks;
using Marten;
using Marten.AspNetCore;
using JasperFx.Events.Aggregation;
using Marten.Events;
using Microsoft.AspNetCore.Mvc;

namespace IssueService.Controllers;

// Simple events for testing
public record OrderPlaced(string Description, decimal Amount);
public record OrderShipped;

// Guid-identified aggregate for inline projection
public class Order
{
    public Guid Id { get; set; }
    public string Description { get; set; }
    public decimal Amount { get; set; }
    public bool Shipped { get; set; }

    public void Apply(OrderPlaced placed)
    {
        Description = placed.Description;
        Amount = placed.Amount;
    }

    public void Apply(OrderShipped _) => Shipped = true;
}

// String-identified aggregate for inline projection
public class NamedOrder
{
    public string Id { get; set; }
    public string Description { get; set; }
    public decimal Amount { get; set; }
    public bool Shipped { get; set; }

    public void Apply(OrderPlaced placed)
    {
        Description = placed.Description;
        Amount = placed.Amount;
    }

    public void Apply(OrderShipped _) => Shipped = true;
}

#region sample_natural_key_aggregate_for_write_latest

// GH-6322: an aggregate found by its natural key
public readonly record struct OrderNumber(string Value);

public record KeyedOrderPlaced(OrderNumber Number, string Description, decimal Amount);

public class KeyedOrder
{
    public Guid Id { get; set; }

    [NaturalKey]
    public OrderNumber Number { get; set; }

    public string Description { get; set; }
    public decimal Amount { get; set; }
    public bool Shipped { get; set; }

    [NaturalKeySource]
    public void Apply(KeyedOrderPlaced placed)
    {
        Number = placed.Number;
        Description = placed.Description;
        Amount = placed.Amount;
    }

    public void Apply(OrderShipped _) => Shipped = true;
}

#endregion

public class WriteLatestController: ControllerBase
{
    #region sample_write_latest_aggregate_to_httpresponse

    [HttpGet("/order/{orderId:guid}")]
    public Task GetOrder(Guid orderId, [FromServices] IDocumentSession session)
    {
        // Streams the raw JSON of the projected aggregate to the HTTP response
        // without deserialization/serialization when the projection is stored inline
        return session.Events.WriteLatest<Order>(orderId, HttpContext);
    }

    #endregion

    #region sample_write_latest_aggregate_by_string_to_httpresponse

    [HttpGet("/named-order/{orderId}")]
    public Task GetNamedOrder(string orderId, [FromServices] IDocumentSession session)
    {
        return session.Events.WriteLatest<NamedOrder>(orderId, HttpContext);
    }

    #endregion

    #region sample_write_latest_aggregate_from_a_query_session

    // #6330: a read-only endpoint can stream the aggregate from an IQuerySession
    [HttpGet("/query/order/{orderId:guid}")]
    public Task GetOrderReadOnly(Guid orderId, [FromServices] IQuerySession session)
    {
        return session.Events.WriteLatest<Order>(orderId, HttpContext);
    }

    #endregion

    [HttpGet("/query/named-order/{orderId}")]
    public Task GetNamedOrderReadOnly(string orderId, [FromServices] IQuerySession session)
    {
        return session.Events.WriteLatest<NamedOrder>(orderId, HttpContext);
    }

    #region sample_write_latest_aggregate_by_natural_key_to_httpresponse

    // GH-6322: the aggregate found by its natural key, resolved as FetchLatest<T, TKey> resolves it,
    // with a 404 when no stream has the key
    [HttpGet("/keyed-order/{number}")]
    public Task GetKeyedOrder(string number, [FromServices] IQuerySession session)
    {
        return session.Events.WriteLatest<KeyedOrder, OrderNumber>(new OrderNumber(number), HttpContext);
    }

    #endregion

    [HttpGet("/document-session/keyed-order/{number}")]
    public Task GetKeyedOrderFromDocumentSession(string number, [FromServices] IDocumentSession session)
    {
        return session.Events.WriteLatest<KeyedOrder, OrderNumber>(new OrderNumber(number), HttpContext);
    }
}
