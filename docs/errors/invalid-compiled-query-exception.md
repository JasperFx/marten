# InvalidCompiledQueryException

`Marten.Exceptions.InvalidCompiledQueryException` in the `Marten` package.

Marten can't build a plan for a [compiled query](/documents/querying/compiled-queries) type. The message says which
type and why. The common causes:

- The query's expression uses an asynchronous operator such as `CountAsync()`. Use the synchronous operator, such as
  `Count()`, in the expression; you still run the compiled query asynchronously through `QueryAsync()`.
- A member of the query type can't be a parameter, and the message names it.
- The expression reads a value computed from the query object, in `QueryIs()` or in a `Select()` projection Marten runs
  on the client. A compiled query is planned once, so that value would be frozen at the one it had when the plan was
  built.
- The expression uses a member of the query object as a dictionary key or a list position. Marten writes those into the
  text of the SQL, so only a constant works there.
- The expression itself is one Marten can't translate.

## What to do

- Read the message for the type and the reason.
- Compute a derived value before running the query, and expose it as a member of its own.
- Check the same expression as an ordinary LINQ query first. If that fails too, the cause is the query, not the
  compiled query machinery.

## Related

- [BadLinqExpressionException](./bad-linq-expression-exception)

<AiSkillCallout covers="Marten.Exceptions.InvalidCompiledQueryException" />
