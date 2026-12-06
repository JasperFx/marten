# SessionTransactionUnusableException

`Marten.Exceptions.SessionTransactionUnusableException` in the `Marten` package.

A session that holds one connection open for its whole life can't be used any more, because an earlier failure left
its connection or its transaction in a state nothing can recover. That's a session pinned by `BeginTransactionAsync()`
or `GetConnectionAsync()`, a `Serializable` session, one on a connection you supplied, or one in an ambient or external
transaction. The `InnerException` is the original failure.

There are two ways to get here:

- **The transaction is aborted.** After any statement fails inside a transaction, such as a command timeout,
  PostgreSQL answers `25P02` (`in_failed_sql_transaction`) to everything else until the transaction ends.
- **The connection is broken.** Opening it again would get a different backend, and the transaction the session was
  running died with the old one. Carrying on would run the rest of the session outside its transaction.

## What to do

- Dispose the session, open a new one and do the work again from its inputs. Recovery belongs above the session; a
  Wolverine message retry does exactly that.
- Fix whatever the inner exception reports, such as a slow query that timed out.

## Related

- [MartenCommandException](./marten-command-exception)
- [ConcurrentUpdateException](./concurrent-update-exception)

<AiSkillCallout covers="Marten.Exceptions.SessionTransactionUnusableException" />
