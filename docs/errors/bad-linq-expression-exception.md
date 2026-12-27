# BadLinqExpressionException

`JasperFx.BadLinqExpressionException` in the `JasperFx` package. Polecat and Fisher throw the same type from their own
LINQ providers.

Marten can't translate a LINQ expression into SQL that answers it correctly. That's a refusal, not an empty result:
rather than run a query that could return plausible but wrong rows, Marten stops and tells you which part of the
expression it can't handle. The message names the expression, and usually says why and what to write instead.

The common causes:

- A method or operator Marten has no SQL translation for, such as calling one of your own methods inside `Where()`.
- A member Marten can't locate in the stored JSON, such as a computed property with no backing data or a member the
  serializer doesn't write.
- An operator Marten refuses on purpose, such as `FullJoin`, a [join shape](/documents/querying/linq/group-join) it can't translate, or a comparison on a union type
  member that has no single stored form.
- A `Select()` projection Marten can't build server side and can't safely fall back to running in memory.

## What to do

- Read the message: it names the part of the expression that failed.
- Rewrite the query in terms of stored members and the [supported LINQ operators](/documents/querying/linq/).
  Do the work Marten can't translate in memory after the query, with `ToListAsync()` first.
- For a join Marten refuses, query the documents separately, or use [`Include()`](/documents/querying/linq/include) to load related
  documents in the same round trip.
- For a query LINQ can't express, write the SQL yourself with
  [`QueryAsync<T>(sql)`](/documents/querying/sql) or the [advanced SQL query](/documents/querying/advanced-sql) API.

## Related

- [InvalidCompiledQueryException](./invalid-compiled-query-exception)
- [DocumentIdTypeMismatchException](./document-id-type-mismatch-exception)

<AiSkillCallout covers="JasperFx.BadLinqExpressionException" />
