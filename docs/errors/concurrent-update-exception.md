# ConcurrentUpdateException

`Marten.Exceptions.ConcurrentUpdateException` in the `Marten` package.

PostgreSQL refused to commit a transaction with `40001` (`serialization_failure`): another transaction changed data this
one read, and the two can't both stand. You see it from sessions opened at the `Serializable` or `RepeatableRead`
isolation level.

Marten doesn't retry it for you. Its resiliency policy would replay the operations it already computed, in a new
transaction, and the conflict PostgreSQL caught would turn into a silent lost update. Only your code can resolve it, by
reading the data again and deciding again.

## What to do

- Retry the whole unit of work from its inputs: open a new session, load again, apply the change again and save. A
  Wolverine message retry does exactly that.
- If the conflict is common, make the transactions shorter, or use optimistic concurrency on the documents or streams
  that conflict instead of a stricter isolation level.

## Related

- [ConcurrencyException](https://shared-libs.jasperfx.net/errors/concurrency-exception)
- [SessionTransactionUnusableException](./session-transaction-unusable-exception)

<AiSkillCallout covers="Marten.Exceptions.ConcurrentUpdateException" />
