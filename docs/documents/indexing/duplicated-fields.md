# Duplicated Fields for Faster Querying

One option to speed up queries against the JSONB documents is by duplicating a property or field within the JSONB structure as a separate database column on the document table. When you issue a Linq query using this duplicated property or field, Marten is able to write the SQL query to run against the duplicated field instead of using JSONB operators. This of course only helps for queries using the duplicated field.

::: tip
we strongly recommend using [Computed Indexes/Calculated Indexes](/documents/indexing/computed-indexes) over duplicated fields for most cases to speed up queries. Calculated indexes optimize the querying of a document type without incurring potentially expensive schema changes and extra runtime insert costs.
:::

To create a duplicated field, you can use the `[DuplicateField]` attribute like this:

<!-- snippet: sample_using_attributes_on_document -->
<a id='snippet-sample_using_attributes_on_document'></a>
```cs
[PropertySearching(PropertySearching.ContainmentOperator)]
public class Employee
{
    public int Id;

    // You can optionally override the Postgresql
    // type for the duplicated column in the document
    // storage table
    [DuplicateField(PgType = "text")]
    public string Category;

    // Defining a duplicate column with not null constraint
    [DuplicateField(PgType = "text", NotNull = true)]
    public string Department;
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MartenRegistryExamples.cs#L42-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_attributes_on_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or by using the fluent interface off of `StoreOptions`:

<!-- snippet: sample_indexexamples -->
<a id='snippet-sample_indexexamples'></a>
```cs
var store = DocumentStore.For(options =>
{
    // Add a gin index to the User document type
    options.Schema.For<User>().GinIndexJsonData();

    // Adds a basic btree index to the duplicated
    // field for this property that also overrides
    // the Postgresql database type for the column
    options.Schema.For<User>().Duplicate(x => x.FirstName, pgType: "varchar(50)");

    // Defining a duplicate column with not null constraint
    options.Schema.For<User>().Duplicate(x => x.Department, pgType: "varchar(50)", notNull: true);

    // Customize the index on the duplicated field
    // for FirstName
    options.Schema.For<User>().Duplicate(x => x.FirstName, configure: idx =>
    {
        idx.Name = "idx_special";
        idx.Method = IndexMethod.hash;
    });

    // Customize the index on the duplicated field
    // for UserName to be unique
    options.Schema.For<User>().Duplicate(x => x.UserName, configure: idx =>
    {
        idx.IsUnique = true;
    });

    // Customize the index on the duplicated field
    // for LastName to be in descending order
    options.Schema.For<User>().Duplicate(x => x.LastName, configure: idx =>
    {
        idx.SortOrder = SortOrder.Desc;
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MartenRegistryExamples.cs#L66-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_indexexamples' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the case above, Marten would add an extra columns to the generated `mt_doc_user` table with `first_name` and `department`. Some users find duplicated fields to be useful for user supplied SQL queries.

## Duplicated `DateTime` and `DateTimeOffset` fields

A duplicated `DateTime` member gets a `timestamp without time zone` column. If the member is time zone aware, use
`DateTimeOffset` instead, which gets a `timestamp with time zone` column.

If you really want `timestamp with time zone` for `DateTime` members, you can opt in, either for every duplicated
`DateTime` or for one field:

```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    // Every duplicated DateTime member
    opts.Advanced.DuplicatedFieldUseTimestampWithoutTimeZoneForDateTime = false;

    // Or just this one
    opts.Schema.For<User>().Duplicate(x => x.CreatedOn, pgType: "timestamp with time zone");
});
```

This is not the default, and Marten 10 did not change it, for two reasons. Npgsql only writes a `DateTime` with
`Kind = Utc` to `timestamp with time zone` and throws for anything else, so an application with local or unspecified
`DateTime` values would start failing. And flipping the default would `ALTER` every existing `DateTime` duplicated
column on the next migration.

A `DateTimeOffset` with an offset other than zero is written to its duplicated column in UTC. A `timestamp with time
zone` column keeps the instant and not the offset, so nothing is lost, and a LINQ comparison against the column does
the same with the value it compares to. Earlier versions failed to store such a value, because Npgsql accepts only
offset 0 for that column type ([#6446](https://github.com/JasperFx/marten/issues/6446)).

## Adding a duplicated field to a table that has rows

When a duplicated field is added to a table that already holds documents, the migration fills the new column from
the stored JSON. The same SQL refreshes the column after a patch. That value is the one `Store()` writes for the same
document, including in these cases:

* An enum serialized one way and duplicated the other (`DuplicatedFieldEnumStorage`). An enum stored as a number
  and duplicated as a string gets the member's name, and one stored as a string and duplicated as a number gets its
  value.
* A `DateTime` with a `timestamp with time zone` column keeps the stored instant, whatever the database session's
  time zone.
* A `List<T>`, or another collection that is not an array, of a simple element type gets the same PostgreSQL array
  column an array member does, such as `integer[]` for a `List<int>`. An explicit `pgType` still wins.

Earlier versions wrote the enum's number as text, failed to fill an integer column from an enum name, read a
`timestamp with time zone` value in the session's time zone, and gave a `List<T>` a `jsonb` column that no document
could be stored into ([#6444](https://github.com/JasperFx/marten/issues/6444)).

## Members that cannot be duplicated

Marten refuses these when the document type is first used, with a message naming the member:

* The identity member (`Duplicate(x => x.Id)`). The identity is already the `id` column of the table.
* A `byte[]` member, unless you give it a `bytea` column type. A `byte[]` is serialized as one Base64 string, so
  the default `smallint[]` column could never be filled from the stored document.
* A duplicated field whose index takes the name of another index on the table, such as `Index(x => x.Name)`
  followed by `Duplicate(x => x.Name)`. Every index name on a document table is checked this way, including a name
  set inside the configuration callback of a full-text or ngram index.

Earlier versions accepted these and produced a table model that was wrong or a migration that could only fail
([#6443](https://github.com/JasperFx/marten/issues/6443)).

## Defining Not Null constraint

By default, the duplicate column is created with NULL constraint. If you want to define the duplicate column with a NOT NULL constraint, use `NotNull` property via `DuplicateFieldAttribute` or pass `notNull: true` for the `Duplicate` fluent interface. See the examples above.

## Indexing

By default, Marten adds a [btree index](http://www.postgresql.org/docs/9.4/static/indexes-types.html) (the Postgresql default) to a searchable index, but you can also
customize the generated index with the syntax shown above: The second [nested closure](http://martinfowler.com/dslCatalog/nestedClosure.html) argument is an optional
mechanism to customize the database index generated for the duplicated field.
