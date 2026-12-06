# StreamTypeMissingException

`Marten.Exceptions.StreamTypeMissingException` in the `Marten` package.

`StoreOptions.Events.UseMandatoryStreamTypeDeclaration` is on, and a stream was started without a stream type.

## What to do

Start the stream with one of the `StartStream()` overloads that take the stream type, usually the aggregate type:

```cs
session.Events.StartStream<Order>(orderId, new OrderPlaced(...));
```

## Related

- [InvalidStreamOperationException](./invalid-stream-operation-exception)

<AiSkillCallout covers="Marten.Exceptions.StreamTypeMissingException" />
