# AmbiguousFullTextIndexException

`Marten.Exceptions.AmbiguousFullTextIndexException` in the `Marten` package.

A [full text search](/documents/full-text) can't tell which of a document type's full text indexes to run against.
`PlainTextSearch()`, `Search()` and their siblings choose an index by its text search configuration (`regConfig`)
alone. When a document type has two full text indexes with the same configuration, which is `english` unless you set
one, nothing in the query says which one you meant. Marten refuses rather than pick one, because the other index's
matches would silently never come back.

## What to do

- Give each full text index of the document type its own `regConfig`, and pass that configuration to the search.
- Or combine the members into one full text index, if you mean to search them together.

<AiSkillCallout covers="Marten.Exceptions.AmbiguousFullTextIndexException" />
