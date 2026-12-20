#nullable enable
namespace Marten.Metadata;

/// <summary>
///     Implement this interface on a document type to store a binary payload (a file, an image, a
///     serialized blob) beside the document's JSON. Marten keeps <see cref="BinaryData" /> out of the
///     <c>data</c> column and writes it to its own <c>mt_binary bytea</c> column on the document's table,
///     then puts the bytes back on the document whenever it is loaded. The rest of the document is stored
///     as JSON as usual, so it can be queried, indexed and patched like any other document.
/// </summary>
/// <remarks>
///     <para>
///         The member is never serialized by Marten's own serializers (System.Text.Json and Newtonsoft), in
///         either direction. A raw JSON read (<c>LoadJsonAsync</c>, <c>ToJsonArray</c>, <c>StreamJson</c>)
///         therefore never carries the bytes.
///     </para>
///     <para>
///         PostgreSQL limits a <c>bytea</c> value to 1 GB, and the whole payload is held in memory on both
///         write and read. For larger or streamed content, keep the bytes in a large object or an external
///         blob store and put the reference on the document instead.
///     </para>
/// </remarks>
public interface IBinaryDocument
{
    /// <summary>
    ///     The binary payload, stored in the <c>mt_binary</c> column rather than in the document's JSON.
    ///     Null stores a SQL NULL.
    /// </summary>
    byte[]? BinaryData { get; set; }
}
