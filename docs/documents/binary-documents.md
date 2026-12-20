# Binary Documents <Badge type="tip" text="10.5" />

Some documents are mostly a binary payload, like a file, an image, a PDF or some kind of serialized blob, plus a
little bit of metadata that you want to query by: a file name, a content type, an owner or some tags. You _could_
just put a `byte[]` property on a normal Marten document, but then the bytes are serialized into the JSON as a
base64 string that's a third bigger than the raw bytes and is parsed by PostgreSQL's `jsonb` handling on every
write. The other option is to keep a side table by hand and give up Marten's unit of work, identity map and
metadata for that data.

Marten has a better option. Implement the `JasperFx.IBinaryDocument` marker interface on your document type:

<!-- snippet: sample_binary_document_type -->
<a id='snippet-sample_binary_document_type'></a>
```cs
/// <summary>
///     A file stored as a binary document: the name, content type and tags are JSON in the
///     document's "data" column, and the bytes are in its "mt_binary" bytea column
/// </summary>
public class StoredFile: IBinaryDocument
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public List<string> Tags { get; set; } = new();

    // Never written to the JSON. Marten stores it in mt_binary and puts
    // it back on the document whenever the document is loaded
    public byte[]? BinaryData { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/BinaryDocuments/binary_documents.cs#L29-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_binary_document_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and Marten will:

* Store everything _but_ the `BinaryData` member as JSON in the `data` column, exactly like any other document
* Store the `BinaryData` bytes in a separate `mt_binary bytea` column on the document's table
* Put the bytes back on the document whenever it's loaded

There's nothing else to configure. Using a binary document looks just like using any other document:

<!-- snippet: sample_storing_and_loading_a_binary_document -->
<a id='snippet-sample_storing_and_loading_a_binary_document'></a>
```cs
var file = new StoredFile
{
    Id = Guid.NewGuid(),
    FileName = "invoice.pdf",
    ContentType = "application/pdf",
    BinaryData = await loadPdfAsync()
};

await using (var session = theStore.LightweightSession())
{
    session.Store(file);
    await session.SaveChangesAsync();
}

await using (var query = theStore.QuerySession())
{
    // The bytes come back from mt_binary, the rest from the JSON
    var loaded = await query.LoadAsync<StoredFile>(file.Id);
    loaded!.BinaryData.ShouldBe(file.BinaryData);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/BinaryDocuments/binary_documents.cs#L95-L118' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_storing_and_loading_a_binary_document' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## What Works

The `mt_binary` column is written by every way Marten writes a document:

* `Store()`, `Insert()` and `Update()`, including optimistic concurrency with `IVersioned` and numeric revisions
  with `IRevisioned`
* [Bulk inserts](/documents/storing#bulk-loading), with every `BulkInsertMode`
* [Multi-tenancy](/documents/multi-tenancy), whether conjoined or by separate databases
* [Document hierarchies](/documents/hierarchies), as long as the _root_ of the hierarchy implements `IBinaryDocument`.
  Marten throws an `InvalidDocumentException` if only a sub-class implements the interface, because the bytes live in
  a column on the root's table

And the bytes come back on every way Marten loads a whole document:

* `LoadAsync()` and `LoadManyAsync()`
* LINQ queries that return the document type, including `ToAsyncEnumerable()`, [`Include()`](/documents/querying/linq/include)
  and [compiled queries](/documents/querying/compiled-queries)
* [Batched queries](/documents/querying/batched-queries)
* [Soft-deleted](/documents/deletes#soft-deletes) documents, which keep their bytes until they are hard deleted

All three session types work with binary documents. For dirty-tracked sessions, Marten compares the bytes as well as
the JSON when it looks for changes, so changing only the `BinaryData` (even in place, inside the same array) is
enough for `SaveChangesAsync()` to write the document. To do that, a dirty-tracked session keeps a copy of the bytes of
every binary document it loads, so prefer a lightweight or identity map session when you're loading a lot of large
files.

[Patching](/documents/partial-updates-patching) only changes the JSON and never touches the `mt_binary` column.

LINQ can tell you whether there's a payload at all, and that filter runs against the `mt_binary` column:

<!-- snippet: sample_querying_for_binary_documents_without_a_payload -->
<a id='snippet-sample_querying_for_binary_documents_without_a_payload'></a>
```cs
// Runs against the mt_binary column: "where d.mt_binary is null"
var missing = await query.Query<StoredFile>()
    .Where(x => x.BinaryData == null)
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/BinaryDocuments/binary_documents.cs#L399-L406' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_querying_for_binary_documents_without_a_payload' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Select(x => x.BinaryData)` isn't supported. Load the whole document instead.

## Querying Only the Metadata

Every query that returns the whole document reads the `mt_binary` column, and that's a lot of data to pull over the
wire if you only want a list of file names. Use a `Select()` projection to read just the metadata from the JSON
without ever touching the `mt_binary` column:

<!-- snippet: sample_selecting_binary_document_metadata_only -->
<a id='snippet-sample_selecting_binary_document_metadata_only'></a>
```cs
// Only the JSON is read; the mt_binary column is never selected
var names = await query.Query<StoredFile>()
    .Where(x => x.ContentType == "text/plain")
    .Select(x => new FileSummary(x.Id, x.FileName))
    .ToListAsync();
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/BinaryDocuments/binary_documents.cs#L368-L376' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_selecting_binary_document_metadata_only' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Raw JSON

The bytes are never in the JSON, so anything that reads the raw JSON of a document, like
[the `Json` queries](/documents/querying/query-json), `ToJsonArray()` or the ASP.NET Core
[streaming helpers](/documents/aspnetcore), returns the metadata but not the payload.

## Serialization

Marten keeps the `BinaryData` member out of the JSON with both the System.Text.Json and the Newtonsoft.Json
serializers, in both directions, for any type implementing `IBinaryDocument`. That includes a System.Text.Json
`JsonSerializerContext` registered with `UseTypeInfoResolver()` or by replacing the `TypeInfoResolver` through
`Configure()`. If you replace Newtonsoft's `ContractResolver` with your own, or plug in a completely custom
`ISerializer`, it's up to you to leave `BinaryData` out of the JSON.

A binary document type that's used anywhere else Marten serializes JSON, like inside an event or as a child of another
document, loses its `BinaryData` there.

## Schema Changes

Making an existing document type implement `IBinaryDocument` adds the nullable `mt_binary` column through Marten's
normal [schema migrations](/schema/migrations). Existing documents load with a null `BinaryData`. If those documents
were storing bytes in their JSON before, Marten no longer reads them from there, so you'll need to move that data into
the new column yourself.

## Limits

PostgreSQL limits a `bytea` value to 1 GB, and Marten reads and writes the whole payload in memory. That's fine for
files measured in kilobytes or a few megabytes. For really large or streamed content, keep the bytes somewhere else
like a blob store or PostgreSQL large objects, and store a reference to them on a normal document.
