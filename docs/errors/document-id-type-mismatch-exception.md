# DocumentIdTypeMismatchException

`Marten.Exceptions.DocumentIdTypeMismatchException` in the `Marten` package.

An id of the wrong type was used for a document type. Each document type has one identity type, from its `Id` member
or `[Identity]`, and every load, delete, `Include()` or batch query by id has to use that type. Loading a document with
a `Guid` id by a `string`, or a strong typed id by its inner `Guid`, throws this.

## What to do

- Pass the id as the document's own identity type: `LoadAsync<Order>(orderId)` where `orderId` has the type of
  `Order.Id`.
- For a strong typed id, pass the wrapper type, not the value inside it.
- For `Include()`, the member that holds the related id must have the related document's identity type.

## Related

- [BadLinqExpressionException](./bad-linq-expression-exception)

<AiSkillCallout covers="Marten.Exceptions.DocumentIdTypeMismatchException" />
