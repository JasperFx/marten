# Querying with Postgresql SQL

::: tip
In all the code samples on this page, the `session` variable is of type
`IQuerySession`.
:::

The Marten project strives to make the Linq provider robust and performant, but if there's ever a time when the Linq support is insufficient, you can drop down to using raw SQL to query documents in Marten.

Here's the simplest possible usage to query for `User` documents with a `WHERE` clause:

<!-- snippet: sample_query_for_whole_document_by_where_clause -->
<a id='snippet-sample_query_for_whole_document_by_where_clause'></a>
```cs
var millers = await session
    .QueryAsync<User>("where data ->> 'LastName' = 'Miller'");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/QueryBySql.cs#L10-L15' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_for_whole_document_by_where_clause' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or with parameterized SQL:

<!-- snippet: sample_query_with_sql_and_parameters -->
<a id='snippet-sample_query_with_sql_and_parameters'></a>
```cs
var millers = await session
    .QueryAsync<User>("where data ->> 'LastName' = ?", "Miller");

// custom placeholder parameter
var millers2 = await session
    .QueryAsync<User>('$', "where data ->> 'LastName' = $", "Miller");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/QueryBySql.cs#L20-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_with_sql_and_parameters' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

All of the samples so far are selecting the whole `User` document and merely supplying
a SQL `WHERE` clause, but you can also invoke scalar functions or SQL transforms against
a document body, but in that case you will need to supply the full SQL statement like this:

<!-- snippet: sample_query_by_full_sql -->
<a id='snippet-sample_query_by_full_sql'></a>
```cs
var sumResults = await session
    .QueryAsync<int>("select count(*) from mt_doc_target");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Reading/query_by_sql.cs#L489-L494' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_query_by_full_sql' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Use `session.Schema.For<Target>()` instead of a table name in the SQL, see
[advanced SQL](/documents/querying/advanced-sql). It gives the table that the session reads, also when the schema name or the
version of a projection changes.
:::

When querying single JSONB properties into a primitive/value type, you'll need to cast the value to the respective postgres type:

<!-- snippet: sample_using-queryasync-casting -->
<a id='snippet-sample_using-queryasync-casting'></a>
```cs
var times = await session.QueryAsync<DateTimeOffset>(
    "SELECT (data ->> 'ModifiedAt')::timestamptz from mt_doc_user");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Reading/query_by_sql.cs#L443-L448' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using-queryasync-casting' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The basic rules for how Marten handles user-supplied queries are:

* The `T` argument to `QueryAsync<T>()` denotes the return value of each item
* If the `T` is a [npgsql mapped type](https://www.npgsql.org/doc/types/basic.html) like a .Net `int` or `Guid`, the data is handled by reading the first
  field of the returned data
* If the `T` is not a mapped type, Marten will try to read the first field with the JSON serializer
  for the current `DocumentStore`
* If the SQL starts with the `SELECT` keyword (and it's not case sensitive), or with a `WITH` common table
  expression followed by a `SELECT`, the SQL supplied is used verbatim. Only a `WITH` at the very start counts,
  so the word inside a string literal of a fragment does not
* If the supplied SQL does not start with a `SELECT` keyword, Marten assumes that the `T` is a document
  type and queries that document table with `select data from [the document table name] as d [user supplied fragment]`
* You can omit the `WHERE` keyword and Marten will add that automatically if it's missing
* A fragment that starts with a clause keyword (`WHERE`, `ORDER`, `LIMIT`, `OFFSET`, `GROUP`, `HAVING`, `FOR`, a
  join such as `INNER JOIN` or `LEFT JOIN`, and so on) is appended as it is, without a `WHERE` in front of it.
  A join can refer to the document table by its alias, `d`
