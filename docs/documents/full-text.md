---
description: "Create PostgreSQL full text indexes on Marten documents and search them with LINQ."
---

# Full Text Searching

Full Text Indexes in Marten are built based on [GIN or GiST indexes](/documents/indexing/gin-gist-indexes) utilizing [Postgres built in Text Search functions](https://www.postgresql.org/docs/current/textsearch-controls.html). This enables the possibility to do more sophisticated searching through text fields.

::: warning
Marten requires PostgreSQL 15 or later, and every supported version includes full text search over `jsonb`.
:::

::: tip
Full text search matches words; it misses a paraphrase that shares none of them. To combine keyword relevance with embedding similarity, see [hybrid search](/documents/pgvector#hybrid-search) in the [pgvector support](/documents/pgvector) package. Its keyword half uses the full text indexes described on this page. The other Critter Stack stores have their own versions: [full text search in Polecat](https://polecat.jasperfx.net/documents/querying/full-text-search) and [full text search in Fisher](https://fisher.jasperfx.net/documents/querying/linq/full-text).
:::

For how full-text search combines with vector search, and how the Critter Stack stores compare, see [Full-Text, Vector, and Hybrid Search in Polecat, Fisher, and Marten](https://jasperfx.net/news/full-text-vector-hybrid-search-across-the-critter-stack).

## Defining Full Text Index through Store options

Full Text Indexes can be created using the fluent interface of `StoreOptions` like this:

* one index for whole document - all document properties values will be indexed

<!-- snippet: sample_using_whole_document_full_text_index_through_store_options_with_default -->
<a id='snippet-sample_using_whole_document_full_text_index_through_store_options_with_default'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // This creates
    _.Schema.For<User>().FullTextIndex();
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L96-L106' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_whole_document_full_text_index_through_store_options_with_default' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip INFO
If you don't specify language (regConfig) - by default it will be created with 'english' value.
:::

* single property - there is possibility to specify specific property to be indexed

<!-- snippet: sample_using_a_single_property_full_text_index_through_store_options_with_default -->
<a id='snippet-sample_using_a_single_property_full_text_index_through_store_options_with_default'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // This creates
    _.Schema.For<User>().FullTextIndex(d => d.FirstName);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L111-L121' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_a_single_property_full_text_index_through_store_options_with_default' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* single property with custom settings

<!-- snippet: sample_using_a_single_property_full_text_index_through_store_options_with_custom_settings -->
<a id='snippet-sample_using_a_single_property_full_text_index_through_store_options_with_custom_settings'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // This creates
    _.Schema.For<User>().FullTextIndex(
        index =>
        {
            index.Name = "mt_custom_italian_user_fts_idx";
            index.RegConfig = "italian";
        },
        d => d.FirstName);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L126-L142' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_a_single_property_full_text_index_through_store_options_with_custom_settings' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* multiple properties

<!-- snippet: sample_using_multiple_properties_full_text_index_through_store_options_with_default -->
<a id='snippet-sample_using_multiple_properties_full_text_index_through_store_options_with_default'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // This creates
    _.Schema.For<User>().FullTextIndex(d => d.FirstName, d => d.LastName);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L147-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_multiple_properties_full_text_index_through_store_options_with_default' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* multiple properties with custom settings

<!-- snippet: sample_using_multiple_properties_full_text_index_through_store_options_with_custom_settings -->
<a id='snippet-sample_using_multiple_properties_full_text_index_through_store_options_with_custom_settings'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // This creates
    _.Schema.For<User>().FullTextIndex(
        index =>
        {
            index.Name = "mt_custom_italian_user_fts_idx";
            index.RegConfig = "italian";
        },
        d => d.FirstName, d => d.LastName);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L162-L178' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_multiple_properties_full_text_index_through_store_options_with_custom_settings' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* more than one index for document with different languages (regConfig)

<!-- snippet: sample_using_more_than_one_full_text_index_through_store_options_with_different_reg_config -->
<a id='snippet-sample_using_more_than_one_full_text_index_through_store_options_with_different_reg_config'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // This creates
    _.Schema.For<User>()
        .FullTextIndex(d => d.FirstName) //by default it will use "english"
        .FullTextIndex("italian", d => d.LastName);
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L183-L195' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_more_than_one_full_text_index_through_store_options_with_different_reg_config' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Defining Full Text  Index through Attribute

Full Text  Indexes can be created using the `[FullTextIndex]` attribute like this:

* one index for whole document - by setting attribute on the class all document properties values will be indexed

<!-- snippet: sample_using_a_full_text_index_through_attribute_on_class_with_default -->
<a id='snippet-sample_using_a_full_text_index_through_attribute_on_class_with_default'></a>
```cs
[FullTextIndex]
public class Book
{
    public Guid Id { get; set; }

    public string Title { get; set; }

    public string Author { get; set; }

    public string Information { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L21-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_a_full_text_index_through_attribute_on_class_with_default' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* single property

<!-- snippet: sample_using_a_single_property_full_text_index_through_attribute_with_default -->
<a id='snippet-sample_using_a_single_property_full_text_index_through_attribute_with_default'></a>
```cs
public class UserProfile
{
    public Guid Id { get; set; }

    [FullTextIndex] public string Information { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L37-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_a_single_property_full_text_index_through_attribute_with_default' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip INFO
If you don't specify regConfig - by default it will be created with 'english' value.
:::

* single property with custom settings

<!-- snippet: sample_using_a_single_property_full_text_index_through_attribute_with_custom_settings -->
<a id='snippet-sample_using_a_single_property_full_text_index_through_attribute_with_custom_settings'></a>
```cs
public class UserDetails
{
    private const string FullTextIndexName = "mt_custom_user_details_fts_idx";

    public Guid Id { get; set; }

    [FullTextIndex(IndexName = FullTextIndexName, RegConfig = "italian")]
    public string Details { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L48-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_a_single_property_full_text_index_through_attribute_with_custom_settings' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* multiple properties

<!-- snippet: sample_using_multiple_properties_full_text_index_through_attribute_with_default -->
<a id='snippet-sample_using_multiple_properties_full_text_index_through_attribute_with_default'></a>
```cs
public class Article
{
    public Guid Id { get; set; }

    [FullTextIndex] public string Heading { get; set; }

    [FullTextIndex] public string Text { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L62-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_multiple_properties_full_text_index_through_attribute_with_default' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip INFO
Properties share one index when they have the same `IndexName`. With no `IndexName`, properties with the same `RegConfig`
share one, including the default `english`.
:::

* multiple indexes for multiple properties with custom settings

<!-- snippet: sample_using_multiple_properties_full_text_index_through_attribute_with_custom_settings -->
<a id='snippet-sample_using_multiple_properties_full_text_index_through_attribute_with_custom_settings'></a>
```cs
public class BlogPost
{
    public Guid Id { get; set; }

    public string Category { get; set; }

    [FullTextIndex] public string EnglishText { get; set; }

    [FullTextIndex(RegConfig = "italian")] public string ItalianText { get; set; }

    [FullTextIndex(RegConfig = "french")] public string FrenchText { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L75-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_multiple_properties_full_text_index_through_attribute_with_custom_settings' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Text Search {#text-search}

Postgres contains built in [Text Search functions](https://www.postgresql.org/docs/current/textsearch-controls.html). They enable the possibility to do more sophisticated searching through text fields. Marten gives possibility to define full text indexes and perform queries on them.
Five full text search operators are supported, one per PostgreSQL query function plus a prefix form built on `to_tsquery`:

* regular Search (to_tsquery)

<!-- snippet: sample_search_in_query_sample -->
<a id='snippet-sample_search_in_query_sample'></a>
```cs
var posts = (await session.Query<BlogPost>()
    .Where(x => x.Search("somefilter"))
    .ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L258-L264' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_search_in_query_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* plain text Search (plainto_tsquery)

<!-- snippet: sample_plain_search_in_query_sample -->
<a id='snippet-sample_plain_search_in_query_sample'></a>
```cs
var posts = (await session.Query<BlogPost>()
    .Where(x => x.PlainTextSearch("somefilter"))
    .ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L287-L293' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_plain_search_in_query_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* phrase Search (phraseto_tsquery)

<!-- snippet: sample_phrase_search_in_query_sample -->
<a id='snippet-sample_phrase_search_in_query_sample'></a>
```cs
var posts = (await session.Query<BlogPost>()
    .Where(x => x.PhraseSearch("somefilter"))
    .ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L316-L322' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_phrase_search_in_query_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* web-style Search ([websearch_to_tsquery](https://www.postgresql.org/docs/current/textsearch-controls.html))

<!-- snippet: sample_web_search_in_query_sample -->
<a id='snippet-sample_web_search_in_query_sample'></a>
```cs
var posts = (await session.Query<BlogPost>()
    .Where(x => x.WebStyleSearch("somefilter"))
    .ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L345-L351' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_web_search_in_query_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* prefix Search (to_tsquery with the `:*` prefix operator on every word)

<!-- snippet: sample_prefix_search_in_query_sample -->
<a id='snippet-sample_prefix_search_in_query_sample'></a>
```cs
var results = (await session.Query<BlogPost>()
    .Where(x => x.PrefixSearch("Priced"))
    .ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L966-L970' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_prefix_search_in_query_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`PrefixSearch` rewrites the term before it reaches PostgreSQL: the words are split on whitespace and each becomes a quoted prefix lexeme, joined with `&`, so `"Priced idea"` is sent as `'Priced':* & 'idea':*`. That is the difference from `Search("Priced")`, which asks for the whole lexeme and does not match `PricedIdeaScreening`. Reach for it when the indexed text is an identifier rather than prose: enum values stored as strings, concatenated codes, type-ahead over names. Because the words are joined with `&`, every word must prefix-match something in the document.

Unlike `Search`, whose term may carry lexeme patterns of your own, `PrefixSearch` takes raw input: the quoting means a search box's `&`, `|`, `!`, `(`, `)`, `:`, `'` or `\` is searched for rather than parsed as query syntax. Postgres treats such a character inside a quoted lexeme as a word separator, so `"Priced:idea"` searches for the phrase `Priced idea` and a word made of nothing but operators drops out of the query. <Badge type="tip" text="9.46" /> Before 9.46 those characters reached `to_tsquery` as syntax and came back as `42601: syntax error in tsquery`.

One thing to know about any prefix search: a prefix is matched against the *stemmed* lexemes the index holds, so with the default `english` configuration `"screen"` matches `Screening` but a prefix that only exists in the unstemmed word may not.

Ranking a prefix search needs the rewritten form spelled out. `OrderByTextRank` takes the term and the query function as you would pass them to PostgreSQL, so pair `PrefixSearch("Priced idea")` with `OrderByTextRank("Priced:* & idea:*", TextSearchFunction.Raw)` (see [Ordering by relevance](#ordering-by-relevance) below).

All types of Text Searches can be combined with other Linq queries

<!-- snippet: sample_text_search_combined_with_other_query_sample -->
<a id='snippet-sample_text_search_combined_with_other_query_sample'></a>
```cs
var posts = (await session.Query<BlogPost>()
    .Where(x => x.Category == "LifeStyle")
    .Where(x => x.PhraseSearch("somefilter"))
    .ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L375-L382' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_text_search_combined_with_other_query_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

They allow also to specify language (regConfig) of the text search query (by default `english` is being used)

<!-- snippet: sample_text_search_with_non_default_regconfig_sample -->
<a id='snippet-sample_text_search_with_non_default_regconfig_sample'></a>
```cs
var posts = (await session.Query<BlogPost>()
    .Where(x => x.PhraseSearch("somefilter", "italian"))
    .ToListAsync());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L405-L411' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_text_search_with_non_default_regconfig_sample' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### When no index matches the regConfig <Badge type="tip" text="9.37" />

Every search operator takes a `regConfig`, defaulting to `english`, and it selects **which index the
search runs against**. If the document has no index for that configuration, Marten does not fail — it
falls back to `to_tsvector(regConfig, d.data)` over the whole stored document.

The rows that come back are still correct. What changes is worth knowing about:

* **No index can serve that expression**, so it is a sequential scan that re-parses every document's
  JSON on every query. It is fine in development and degrades with table size.
* **Every string in the document becomes matchable**, not just the members you indexed, so a term
  occurring in an unrelated field now matches.

Since 9.37 Marten logs a warning the first time this happens for a given document type and
`regConfig`, naming both what it looked for and what is actually indexed:

```text
Full text search on BlogPost looked for a 'english' index and found none. Indexed
configurations: italian. Falling back to an unindexed scan of the whole document, which
cannot use any index and searches every string in the document rather than the indexed
members. Register an index for 'english', or pass one of the configured values as the
search's regConfig.
```

The usual cause is an index declared with one configuration and a search left on the default — easy
to hit through `HybridSearchAsync`, whose `RegConfig` defaults to `english` and which callers rarely
set explicitly.

::: tip
A document with **no** full text index at all does not warn. Searching the whole stored document is
the intended behavior there, not a mistake, so warning about it would fire on correct code.
:::

The warning goes to the `ILogger` Marten was given — the one registered through `AddMarten()`'s
service provider — and fires once per document type and `regConfig` for the life of the store, rather
than on every query.

### Session shortcuts

Each operator also has a one-call form on `IQuerySession` for the common case of "every document of a type matching this text": `SearchAsync<T>`, `PlainTextSearchAsync<T>`, `PhraseSearchAsync<T>`, `WebStyleSearchAsync<T>` and `PrefixSearchAsync<T>`, each taking the term, an optional `regConfig` (default `english`) and a cancellation token. They are exactly `Query<T>().Where(x => x.XxxSearch(term, regConfig)).ToListAsync()` and add nothing else, so switch to the LINQ form the moment you need another predicate, an ordering or a page.

<!-- snippet: sample_prefix_search_async -->
<a id='snippet-sample_prefix_search_async'></a>
```cs
var results = await session.PrefixSearchAsync<BlogPost>("Priced idea");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/full_text_index.cs#L994-L996' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_prefix_search_async' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Weighted Full Text Indexes and Relevance Ranking <Badge type="tip" text="9.31" />

By default a full text index concatenates its members into one flat vector, so a match in a title is
exactly as relevant as a match in a long description. PostgreSQL can do better: `setweight()` labels
each member, and `ts_rank()` then scores a title match above a body match.

### Weighting the index

```csharp
opts.Schema.For<Achievement>().WeightedFullTextIndex(idx => idx
    .Weighted(a => a.Title, TextSearchWeight.A)
    .Weighted(a => a.Tagline, TextSearchWeight.B)
    .Weighted(a => a.Description, TextSearchWeight.C));
```

which produces:

```sql
create index mt_doc_achievement_idx_fts on public.mt_doc_achievement using gin ((
  setweight(to_tsvector('english', coalesce(data ->> 'Title', '')), 'A') ||
  setweight(to_tsvector('english', coalesce(data ->> 'Tagline', '')), 'B') ||
  setweight(to_tsvector('english', coalesce(data ->> 'Description', '')), 'C')
));
```

Note that each member is converted to a vector *separately* and the vectors are concatenated. That is
what `setweight` requires, and it is why weighting is a distinct method rather than an option on
`FullTextIndex()` — the DDL is a different shape, not a configured variant of the same one.

There are four weight labels, `A` through `D`. They carry no numbers of their own; the rank function
supplies those, defaulting to `{D, C, B, A} = {0.1, 0.2, 0.4, 1.0}`. `D` is what an unlabelled vector
already means, so it is the default.

::: warning
A weighted index needs at least two *different* weights. Weighting expresses a relative ordering, so
one weight — or the same weight on every member — ranks nothing, and Marten refuses it at
configuration time rather than emitting an index that looks weighted and is not.
:::

### Ordering by relevance

`OrderByTextRank()` sorts by `ts_rank()`, highest first:

```csharp
var results = await session
    .Query<Achievement>()
    .Where(a => a.WebStyleSearch(term))
    .OrderByTextRank(term, TextSearchFunction.WebStyle)
    .ToListAsync();
```

Use `ThenByTextRank()` to add relevance after another ordering.

The search function is explicit and has no default. Ranking with a different `tsquery` function than
the `Where` clause used is always a mistake, and a friendly default would be occasionally wrong and
silently so — so pass the one that matches your filter: `Plain`, `Phrase`, `WebStyle` or `Raw`.

The rank resolves the *same* tsvector the `Where` clause matched on, read from the index definition.
That is deliberate rather than incidental: a rank computed over a different vector than the filter
matched on returns rows in an order that looks plausible and means nothing, which is a far quieter
failure than returning the wrong rows.

::: tip
The search term is passed as a parameter rather than interpolated into the SQL.
:::

### Costs worth knowing before you use it

**GIN indexes cannot order.** `ts_rank` is a post-filter sort over everything the `@@` matched, so
ranking a broad query sorts a lot of rows. Narrow the filter before reaching for the rank.

**Adding weights to an existing index is not a free migration.** Weights change the index expression,
so Weasel drops and recreates the index on the next schema apply. On a large table that is an outage
rather than a migration — consider building it out of band, as described in
[the ignore-indexes documentation](/documents/indexing/ignore-indexes).

**One index per text search configuration.** If a document has two full text indexes sharing a
`regConfig`, Marten cannot tell which one a search means and will refuse the query rather than pick
one. Give them different `regConfig` values, or register a single index covering every member you
want to search.

## Partial text search in a multi-word text (NGram search)

Marten provides the ability to search partial text or words in a string containing multiple words using NGram search. This is quite similar in functionality to [NGrams in Elastic Search](https://www.elastic.co/guide/en/elasticsearch/reference/current/analysis-ngram-tokenizer.html). As an example, we can now accurately match `rich com text` within `Communicating Across Contexts (Enriched)`. NGram search uses English by default. NGram search also encompasses and handles unigrams, bigrams and trigrams. This functionality is added in v5.

<!-- snippet: sample_ngram_search -->
<a id='snippet-sample_ngram_search'></a>
```cs
var result = await session
    .Query<User>()
    .Where(x => x.UserName.NgramSearch(term))
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/NgramSearchTests.cs#L72-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ngram_search' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_ngram_search-1'></a>
```cs
var store = DocumentStore.For(_ =>
{
    _.Connection(Marten.Testing.Harness.ConnectionSource.ConnectionString);
    _.DatabaseSchemaName = "ngram_test";

    // This creates an ngram index for efficient sub string based matching
    _.Schema.For<User>().NgramIndex(x => x.UserName);
});

await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

await using var session = store.LightweightSession();

string term = null;
for (var i = 1; i < 4; i++)
{
    var guid = $"{Guid.NewGuid():N}";
    term ??= guid.Substring(5);

    var newUser = new User(i, $"Test user {guid}");

    session.Store(newUser);
}

await session.SaveChangesAsync();

var result = await session
    .Query<User>()
    .Where(x => x.UserName.NgramSearch(term))
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/NgramSearchTests.cs#L87-L118' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ngram_search-1' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_ngram_search-2'></a>
```cs
var result = await session
    .Query<User>()
    .Where(x => x.Address.Line1.NgramSearch(term))
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/NgramSearchTests.cs#L153-L158' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ngram_search-2' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
Especially when writing unit tests which uses `NGramSearch` ensure to call `await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();` which will add the required system functions to database for using it.
:::

::: warning
When you call `NGramSearch`, ensure to call it on a string property/field of the document rather than on the document itself.

* `await session.Query<User>().Where(x => x.Address.Line1.NgramSearch(term))` - accessing NGramSearch on any string property is the right usage. ✅
* `await session.Query<User>().Where(x => x.NgramSearch(term))` Don't target the NGramSearch on the document `User`, it won't work. ❌
* `await session.Query<User>().Where(x => x.Name.ToLower().NgramSearch(term))` Don't target the NGramSearch on a computed property on the document `User` i.e. `x.Name.ToLower()`, it won't work. ❌
:::

## NGram search on non-English text <Badge type="tip" text="7.39.5" />

If you want to use NGram search on non-English text, Marten provides a mechanism via an opt-in `storeOptions.Advanced.UseNGramSearchWithUnaccent = true` which uses [Postgres unaccent extension](https://www.postgresql.org/docs/current/unaccent.html) for applying before creating ngrams and on search input for a better multilingual experience. Check the sample code below:

<!-- snippet: sample_ngram_search_unaccent -->
<a id='snippet-sample_ngram_search_unaccent'></a>
```cs
var store = DocumentStore.For(_ =>
{
   _.Connection(Marten.Testing.Harness.ConnectionSource.ConnectionString);
   _.DatabaseSchemaName = "ngram_test_unaccent";
   _.Schema.For<User>().NgramIndex(x => x.UserName);
   _.Advanced.UseNGramSearchWithUnaccent = true;
});

await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

await using var session = store.LightweightSession();
//The ngram uðmu should only exist in bjork, if special characters ignored it will return Umut
var umut = new User(1, "Umut Aral");
var bjork = new User(2, "Björk Guðmundsdóttir");

//The ngram øre should only exist in bjork, if special characters ignored it will return Chris Rea
var kierkegaard = new User(3, "Søren Kierkegaard");
var rea = new User(4, "Chris Rea");

session.Store(umut);
session.Store(bjork);
session.Store(kierkegaard);
session.Store(rea);

await session.SaveChangesAsync();

var result = await session
   .Query<User>()
   .Where(x => x.UserName.NgramSearch("uðmu") || x.UserName.NgramSearch("øre"))
   .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/NgramSearchTests.cs#L167-L199' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ngram_search_unaccent' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
Especially when writing unit tests which uses `NGramSearch` ensure to call `await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();` which will add the required system functions as well the unaccent extension to database for use (when `UseNGramSearchWithUnaccent` is set to `true`).
:::

## NGram Search Across Multiple Properties <Badge type="tip" text="7.39.5" />

In many cases, you may want to perform partial text search across multiple fields like `UserName`, `FirstName`, and `LastName`.  

A naive approach might be to apply individual Ngram indexes and search each field separately:

::: danger Don't do this
This results in multiple indexes per document and requires complex `LINQ` queries to combine the results — inefficient and hard to maintain.
:::
```csharp
// Inefficient and verbose
var store = DocumentStore.For(_ =>
{
    _.Connection(ConnectionSource.ConnectionString);

    // Too many indexes
    _.Schema.For<User>().NgramIndex(d => d.UserName);
    _.Schema.For<User>().NgramIndex(d => d.FirstName);
    _.Schema.For<User>().NgramIndex(d => d.LastName);
});

var result = await session
    .Query<User>()
    .Where(x => x.UserName.NgramSearch(term) 
             || x.FirstName.NgramSearch(term) 
             || x.LastName.NgramSearch(term))
    .ToListAsync();
```
Instead, define a computed property that concatenates the values into a single field, and index that:
```csharp
public class User
{
    public Guid Id { get; set; }
    public string UserName { get; set; }
    public string FirstName { get; set; }
    public string LastName { get; set; }

    // Combine searchable fields
    public string SearchString => $"{UserName} {FirstName} {LastName}";
}
```
Then configure the Ngram index on that property:

```csharp
    _.Schema.For<User>().NgramIndex(x => x.SearchString);
```
This simplifies querying:
```csharp
var result = await session
    .Query<User>()
    .Where(x => x.SearchString.NgramSearch(term))
    .ToListAsync();
```

### Sorting NGram Results by Relevance <Badge type="tip" text="8.29" />

Use `OrderByNgramRank()` to sort ngram search results by relevance using PostgreSQL's
`ts_rank()` function. Results are ordered by highest relevance first (descending):

```csharp
var results = await session
    .Query<User>()
    .Where(x => x.SearchString.NgramSearch("search term"))
    .OrderByNgramRank(x => x.SearchString, "search term")
    .ToListAsync();
```

This generates SQL like:
```sql
SELECT d.data FROM mt_doc_user d
WHERE mt_grams_vector(d.data ->> 'SearchString', FALSE) @@ mt_grams_query($1, FALSE)
ORDER BY ts_rank(mt_grams_vector(d.data ->> 'SearchString', FALSE), mt_grams_query('search term', FALSE)) DESC
```

`OrderByNgramRank()` can be combined with `Select()`, `Take()`, and other LINQ operators:

```csharp
var topResults = await session
    .Query<User>()
    .Where(x => x.SearchString.NgramSearch(term))
    .OrderByNgramRank(x => x.SearchString, term)
    .Take(10)
    .Select(x => new { x.Id, x.SearchString })
    .ToListAsync();
```
