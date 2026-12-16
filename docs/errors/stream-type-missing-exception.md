# StreamTypeMissingException

`Marten.Exceptions.StreamTypeMissingException` in the `Marten` package.

`StoreOptions.Events.UseMandatoryStreamTypeDeclaration` is on, and a stream was started without a stream type.

## What to do

Start the stream with one of the `StartStream()` overloads that take the stream type, usually the aggregate type:

```cs
session.Events.StartStream<Order>(orderId, new OrderPlaced(...));
```

## A missing stream appended to without a stream type

The same setting refuses a plain `Append()` that would start a new stream without declaring its type. That refusal is a
`JasperFx.Events.NonExistentStreamException` thrown from `SaveChangesAsync()`, so existing catches keep working, and its
message links here:

```text
Event stream '...' does not exist, and this Append would start it without a stream type.
UseMandatoryStreamTypeDeclaration requires every new stream to declare its stream type: start it with StartStream<T>(),
or set the aggregate type on the append (StreamAction.AggregateType) before saving.
```

Either start the stream with `StartStream<T>()`, or declare the type on the append, which then starts the stream when it is
missing and records that type on it ([#6325](https://github.com/JasperFx/marten/issues/6325)):

```cs
var action = session.Events.Append(orderId, new OrderShipped(...));
action.AggregateType = typeof(Order);
```

`FetchForWriting<T>()` declares the type for you. See
[mandatory stream types](/events/appending#mandatory-stream-types).

## Related

- [InvalidStreamOperationException](./invalid-stream-operation-exception)

<AiSkillCallout covers="Marten.Exceptions.StreamTypeMissingException" />
