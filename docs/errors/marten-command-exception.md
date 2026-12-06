# MartenCommandException

`Marten.Exceptions.MartenCommandException` in the `Marten` package.

A command Marten sent to PostgreSQL failed, and nothing translated the failure into a more specific exception. Marten
wraps the `NpgsqlException` in this exception so that the message carries the SQL it ran. `CommandText` holds that SQL
too, and `Command` holds the command with its parameters when there was a single one. The original
`PostgresException`, with its `SqlState`, is the `InnerException`.

Two subclasses share this page: `MartenCommandNotSupportedException`, when PostgreSQL rejects a feature its version
or configuration doesn't support (`Reason` says which), and `InvalidConnectionStringException`.

## What to do

Look at the `SqlState` of the inner `PostgresException` first:

- **`57014` (`query_canceled`).** The command ran past its timeout: `StoreOptions.CommandTimeout`, the connection
  string's `Command Timeout`, `SessionOptions.Timeout` for one session, or PostgreSQL's own `statement_timeout`. Find out why the query is slow before raising the timeout: a
  missing [index](/documents/indexing/) on the members you filter or sort by, a query that returns far more rows than
  it needs, or another transaction holding locks on the rows. When the message says
  *"This may be caused by trying to read locked rows"*, it's the last one.
- **`42P01` (`undefined_table`) or `42703` (`undefined_column`).** The database schema doesn't match the configuration.
  With `AutoCreate.None`, apply the [schema migrations](/schema/migrations) before the application uses the new
  configuration, for example with `ApplyAllDatabaseChangesOnStartup()` or `dotnet run -- db-apply`.
- **`3D000` (`invalid_catalog_name`).** The database doesn't exist. Create it, or let Marten create it with
  [`CreateDatabasesForTenants()`](/schema/#create-database).
- **`53300` (`too_many_connections`).** The application opens more connections than the server allows. Dispose
  sessions promptly, and size the connection pool against the server's `max_connections`.

To get a typed exception of your own for a particular `SqlState`, register an exception transform on
`opts.Advanced.ExceptionTransforms`. It runs before Marten's.

## Related

- [ConcurrentUpdateException](./concurrent-update-exception)
- [SessionTransactionUnusableException](./session-transaction-unusable-exception)
- [MartenSchemaException](./marten-schema-exception)

<AiSkillCallout covers="Marten.Exceptions.MartenCommandException,Marten.Exceptions.MartenCommandNotSupportedException" />
