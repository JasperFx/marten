# MartenSchemaException

`Marten.Exceptions.MartenSchemaException` in the `Marten` package.

Marten ran DDL to create or change the database schema, and PostgreSQL rejected it. The message holds the DDL that
failed, and the `InnerException` holds PostgreSQL's reason.

The common causes:

- The database user can't create or alter the objects, for example no `CREATE` privilege on the schema.
- A change Marten can't make in place, such as a type change on a column that holds data, or a unique index over rows
  that aren't unique.
- Another node changing the same schema at the same moment.

## What to do

- Read the inner exception for the reason, and the DDL in the message for what Marten tried.
- In production, apply schema changes as a deployment step rather than at runtime: export them with
  `dotnet run -- db-patch` or run `dotnet run -- db-apply` with a user that owns the schema, and run the application
  with `AutoCreate.None`. See [schema migrations](/schema/migrations).
- With `ApplyAllDatabaseChangesOnStartup()` on several nodes, Marten serializes the migration with an advisory lock;
  keep that on rather than migrating from more than one place.

## Related

- [MartenCommandException](./marten-command-exception)

<AiSkillCallout covers="Marten.Exceptions.MartenSchemaException" />
