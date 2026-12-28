# Execute custom SQL in session

Use `QueueSqlCommand(string sql, params object[] parameterValues)` method to register and execute any custom/arbitrary SQL commands with the underlying unit of work, as part of the batched commands within `IDocumentSession`. 

`?` placeholders can be used to denote parameter values. Postgres [type casts `::`](https://www.postgresql.org/docs/15/sql-expressions.html#SQL-SYNTAX-TYPE-CASTS) can be applied to the parameter if needed. If the `?` character is not suitable as a placeholder because you need to use `?` in your sql query, you can change the placeholder by providing an alternative. Pass this in before the sql argument. 

<!-- snippet: sample_queuesqlcommand -->
<a id='snippet-sample_queuesqlcommand'></a>
```cs
theSession.QueueSqlCommand("insert into names (name) values ('Jeremy')");
theSession.QueueSqlCommand("insert into names (name) values ('Babu')");
theSession.Store(Target.Random());
theSession.QueueSqlCommand("insert into names (name) values ('Oskar')");
theSession.Store(Target.Random());
var json = "{ \"answer\": 42 }";
theSession.QueueSqlCommand("insert into data (raw_value) values (?::jsonb)", json);
// Use ^ as the parameter placeholder
theSession.QueueSqlCommand('^', "insert into data (raw_value) values (^::jsonb)", json);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/CoreTests/executing_arbitrary_sql_as_part_of_transaction.cs#L40-L50' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_queuesqlcommand' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Queued SQL Must Not Return Rows

Marten reads the answers of its own statements in a batch by their position, and a statement queued with
`QueueSqlCommand` is expected to answer nothing. A queued statement that returns rows, such as `select 1` or
`select pg_notify('channel', 'payload')`, would move every answer after it by one, so the next statement Marten reads
would get that row instead of its own. An optimistic concurrency check could then pass when it should have failed.

When queued SQL that returns rows sits ahead of a statement whose answer Marten reads, `SaveChangesAsync` throws a
`QueuedSqlReturnedRowsException` that names the queued SQL, and nothing in the batch is committed. Queued SQL that
comes after every such answer is still allowed, as before.

Use a statement that returns no rows instead:

* `notify channel, 'payload'` rather than `select pg_notify('channel', 'payload')`
* a procedure run with `call my_guard(?)` rather than a function run with `select my_guard(?)`, even one that returns `void`
* `insert`, `update` or `delete` without a `returning` clause
