# Calculated Index

::: tip INFO
Calculated indexes are a great way to optimize the querying of a document type without incurring
potentially expensive schema changes and extra runtime insert costs.
:::

If you want to optimize a document type for searches on a certain field within the JSON body without incurring the potential cost of the duplicated field, you can take advantage of Postgresql's [computed index feature](https://www.postgresql.org/docs/current/indexes-expressional.html) within Marten with this syntax:

<!-- snippet: sample_using-a-simple-calculated-index -->
<a id='snippet-sample_using-a-simple-calculated-index'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    _.DatabaseSchemaName = "examples";

    // This creates
    _.Schema.For<User>().Index(x => x.UserName);
});

await using (var session = store.QuerySession())
{
    // Postgresql will be able to use the computed
    // index generated from above
    var somebody = await session
        .Query<User>()
        .FirstOrDefaultAsync(x => x.UserName == "somebody");
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/computed_indexes.cs#L23-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using-a-simple-calculated-index' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the configuration shown above, Marten generates a database index in Postgresql:

```sql
CREATE INDEX mt_doc_user_idx_user_name ON public.mt_doc_user ((data ->> 'UserName'));
```

You can also create calculated indexes for deep or nested properties like this:

<!-- snippet: sample_deep-calculated-index -->
<a id='snippet-sample_deep-calculated-index'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    _.Schema.For<Target>().Index(x => x.Inner.Color);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/computed_indexes.cs#L69-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deep-calculated-index' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The configuration above creates an index like this:

```sql
CREATE INDEX mt_doc_target_idx_inner_color ON public.mt_doc_target (((data -> 'Inner' ->> 'Color')::int));
```

Or create calculated multi-property indexes like this:

<!-- snippet: sample_multi-property-calculated-index -->
<a id='snippet-sample_multi-property-calculated-index'></a>
```cs
var store = DocumentStore.For(_ =>
{
    var columns = new Expression<Func<User, object>>[]
    {
        x => x.FirstName,
        x => x.LastName
    };
    _.Schema.For<User>().Index(columns);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/MultiPropertyCalculatedIndexExamples.cs#L11-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_multi-property-calculated-index' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The configuration above creates an index like this:

```sql
CREATE INDEX mt_doc_user_idx_first_namelast_name ON public.mt_doc_user USING btree (((data ->> 'FirstName'::text)), ((data ->> 'LastName'::text)))
```

## Indexing Date Values

When you need to query by a component of a `DateOnly` or `DateTime` value,  
you can expose that component as a simple read only property and index it.

```csharp
public required DateOnly From { get; set; }

public int FromYear => From.Year;
```

A calculated index can also cover a `DateTime`, `DateTimeOffset`, `DateOnly` or `TimeOnly` member directly, as in
`Index(x => x.ScheduledAt)`. PostgreSQL only indexes immutable expressions, so Marten indexes the member through its
`mt_immutable_timestamp`, `mt_immutable_timestamptz`, `mt_immutable_date` or `mt_immutable_time` helper function, and
LINQ queries against that member use the same expression, so they can use the index.

## Multi-Column Indexes <Badge type="tip" text="7.0" />

You can specify multi-field computed indexes through anonymous types like so:

<!-- snippet: sample_multi_column_index -->
<a id='snippet-sample_multi_column_index'></a>
```cs
var store = DocumentStore.For(opts =>
{
    // This creates a single index against both FirstName and ListName
    opts.Schema.For<User>().Index(x => new { x.FirstName, x.LastName });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/computed_indexes.cs#L155-L163' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_multi_column_index' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Customizing a Calculated Index

You have some ability to customize the calculated index by passing a second Lambda `Action` into
the `Index()` method as shown below:

<!-- snippet: sample_customizing-calculated-index -->
<a id='snippet-sample_customizing-calculated-index'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // The second, optional argument to Index()
    // allows you to customize the calculated index
    _.Schema.For<Target>().MultiTenanted().Index(x => x.String, x =>
    {
        // Change the index method. "btree" is the default, and the
        // only method that PostgreSQL supports for a unique index
        x.Method = IndexMethod.btree;

        // Force the index to be generated with casing rules
        x.Casing = ComputedIndex.Casings.Lower;

        // Override the index name if you want
        x.Name = "mt_my_name";

        // Toggle whether or not the index is concurrent
        // Default is false
        x.IsConcurrent = true;

        // Toggle whether or not the index is a UNIQUE
        // index
        x.IsUnique = true;

        // Toggle whether index value will be constrained unique in scope of whole document table (Global)
        // or in a scope of a single tenant (PerTenant)
        // Default is Global
        x.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;

        // Partial index by supplying a condition
        x.Predicate = "(data ->> 'Number')::int > 10";
    });

    // For B-tree indexes, it's also possible to change
    // the sort order from the default of "ascending"
    _.Schema.For<User>().Index(x => x.LastName, x =>
    {
        // Change the sort order to descending
        x.SortOrder = SortOrder.Desc;
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/computed_indexes.cs#L82-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_customizing-calculated-index' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each calculated index on a document type needs its own name. Declaring the same index twice, such as `Index()` on the
same member a second time, or again with only `Casing = Lower`, throws an `InvalidOperationException` when the document
type is configured. To keep a second index over the same member, set its `Name` in the customization `Action`. See
[Declaring the same computed index twice throws](/migration-guide#declaring-the-same-computed-index-twice-throws).

### More Index Options {#more-index-options}

The same Lambda can set any other option of a PostgreSQL index:

<!-- snippet: sample_more_index_options -->
<a id='snippet-sample_more_index_options'></a>
```cs
opts.Schema.For<Voucher>()
    .Duplicate(x => x.RedeemedAt)
    .Index(x => x.Code, x =>
    {
        x.IsUnique = true;

        // Treat nulls as equal, so that only one document can have no Code
        x.NullsNotDistinct = true;

        // Copy other columns of the table into the index
        x.IncludeColumns = ["redeemed_at"];
    })
    .Index(x => x.CustomerId, x =>
    {
        x.SortOrder = SortOrder.Desc;
        x.NullsSortOrder = NullsSortOrder.Last;

        // Leave free space in the index pages for later updates
        x.FillFactor = 80;
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/index_option_samples.cs#L29-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_more_index_options' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| Option | PostgreSQL equivalent |
| --- | --- |
| `NullsNotDistinct` | `NULLS NOT DISTINCT`. Only affects unique indexes |
| `IncludeColumns` | `INCLUDE (...)`. Takes column names, so [duplicate the field](/documents/indexing/duplicated-fields) first |
| `NullsSortOrder` | `NULLS FIRST` or `NULLS LAST` |
| `FillFactor` | `WITH (fillfactor = ...)` |
| `Collation` | `COLLATE` |
| `TableSpace` | `TABLESPACE` |
