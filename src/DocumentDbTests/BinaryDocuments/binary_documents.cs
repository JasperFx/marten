using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using Marten;
using Marten.Exceptions;
using Marten.Linq;
using Marten.Linq.SoftDeletes;
using Marten.Metadata;
using Marten.Newtonsoft;
using Marten.Patching;
using Marten.Schema;
using Marten.Services;
using Marten.Services.Json;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.BinaryDocuments;

#region sample_binary_document_type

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

#endregion

public class binary_documents: OneOffConfigurationsContext
{
    private static byte[] bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static StoredFile newFile(string name, string? content = "hello")
    {
        return new StoredFile
        {
            Id = Guid.NewGuid(),
            FileName = name,
            ContentType = "text/plain",
            Tags = ["a", "b"],
            BinaryData = content == null ? null : bytes(content)
        };
    }

    private IDocumentSession openSession(DocumentTracking tracking)
    {
        var session = theStore.OpenSession(new SessionOptions { Tracking = tracking });
        Disposables.Add(session);
        return session;
    }

    private async Task<(string Json, byte[]? Binary)> rawRowAsync<T>(object id, DocumentStore? store = null)
    {
        store ??= theStore;
        var table = store.Options.Storage.MappingFor(typeof(T)).TableName.QualifiedName;

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select data::text, mt_binary from {table} where id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue($"no row for {id}");

        var json = reader.GetString(0);
        var binary = await reader.IsDBNullAsync(1) ? null : reader.GetFieldValue<byte[]>(1);
        return (json, binary);
    }

    [Theory]
    [SessionTypes]
    public async Task store_and_load_round_trip(DocumentTracking tracking)
    {
        StoreOptions(_ => { });

        #region sample_storing_and_loading_a_binary_document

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

        #endregion

        var session2 = openSession(tracking);
        var loaded2 = await session2.LoadAsync<StoredFile>(file.Id);
        loaded2.ShouldNotBeNull();
        loaded2.FileName.ShouldBe("invoice.pdf");
        loaded2.ContentType.ShouldBe("application/pdf");
        loaded2.BinaryData.ShouldBe(file.BinaryData);
    }

    private static Task<byte[]> loadPdfAsync() => Task.FromResult(bytes("%PDF-1.7 not really a pdf"));

    public static IEnumerable<object[]> Serializers()
    {
        yield return [SerializerType.SystemTextJson];
        yield return [SerializerType.Newtonsoft];
    }

    private void useSerializer(StoreOptions opts, SerializerType serializer)
    {
        if (serializer == SerializerType.SystemTextJson)
        {
            opts.UseSystemTextJsonForSerialization();
        }
        else
        {
            opts.UseNewtonsoftForSerialization();
        }
    }

    [Theory]
    [MemberData(nameof(Serializers))]
    public async Task the_bytes_are_stored_in_mt_binary_and_never_in_the_json(SerializerType serializer)
    {
        StoreOptions(opts => useSerializer(opts, serializer));

        var file = newFile("one.txt", "binary content");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
        json.ShouldContain("one.txt");
        binary.ShouldBe(bytes("binary content"));

        // The serializer's own output leaves it out too
        theStore.Options.Serializer().ToJson(file).ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<StoredFile>(file.Id))!.BinaryData.ShouldBe(bytes("binary content"));

        // Raw JSON reads do not carry the payload
        var rawJson = await query.Json.FindByIdAsync<StoredFile>(file.Id);
        rawJson.ShouldNotBeNull();
        rawJson.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
    }

    [Theory]
    [MemberData(nameof(Serializers))]
    public async Task camel_casing_does_not_let_the_bytes_into_the_json(SerializerType serializer)
    {
        StoreOptions(opts =>
        {
            if (serializer == SerializerType.SystemTextJson)
            {
                opts.UseSystemTextJsonForSerialization(casing: Casing.CamelCase);
            }
            else
            {
                opts.UseNewtonsoftForSerialization(casing: Casing.CamelCase);
            }
        });

        var file = newFile("camel.txt", "camel");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldNotContain("binaryData", Case.Insensitive);
        json.ShouldContain("fileName");
        binary.ShouldBe(bytes("camel"));
    }

    [Fact]
    public async Task a_source_generated_json_context_leaves_the_bytes_out_too()
    {
        StoreOptions(opts =>
        {
            var serializer = new Marten.Services.SystemTextJsonSerializer();
            serializer.UseTypeInfoResolver(BinaryDocumentsJsonContext.Default);
            opts.Serializer(serializer);
        });

        theStore.Options.Serializer().ToJson(newFile("context.txt", "context"))
            .ShouldNotContain(nameof(IBinaryDocument.BinaryData));

        var file = newFile("context.txt", "context");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldNotContain(nameof(IBinaryDocument.BinaryData));
        binary.ShouldBe(bytes("context"));

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<StoredFile>(file.Id))!.BinaryData.ShouldBe(bytes("context"));
    }

    [Fact]
    public void replacing_the_resolver_through_configure_keeps_the_bytes_out()
    {
        var serializer = new Marten.Services.SystemTextJsonSerializer();
        serializer.Configure(o => o.TypeInfoResolver = BinaryDocumentsJsonContext.Default);

        serializer.ToJson(newFile("configured.txt", "configured")).ShouldNotContain(nameof(IBinaryDocument.BinaryData));
    }

    [Fact]
    public async Task a_null_payload_is_stored_as_null_and_loads_as_null()
    {
        StoreOptions(_ => { });

        var file = newFile("empty.txt", null);
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBeNull();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<StoredFile>(file.Id))!.BinaryData.ShouldBeNull();
    }

    [Fact]
    public async Task an_empty_payload_is_not_null()
    {
        StoreOptions(_ => { });

        var file = newFile("zero.txt", "");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<StoredFile>(file.Id);
        loaded!.BinaryData.ShouldNotBeNull();
        loaded.BinaryData.Length.ShouldBe(0);
    }

    [Fact]
    public async Task insert_update_and_store_all_write_the_payload()
    {
        StoreOptions(_ => { });

        var file = newFile("versions.txt", "v1");
        theSession.Insert(file);
        await theSession.SaveChangesAsync();
        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("v1"));

        await using (var session = theStore.LightweightSession())
        {
            file.BinaryData = bytes("v2");
            session.Update(file);
            await session.SaveChangesAsync();
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("v2"));

        await using (var session = theStore.LightweightSession())
        {
            file.BinaryData = bytes("v3");
            session.Store(file);
            await session.SaveChangesAsync();
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("v3"));

        // Storing null clears the column
        await using (var session = theStore.LightweightSession())
        {
            file.BinaryData = null;
            session.Store(file);
            await session.SaveChangesAsync();
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBeNull();
    }

    [Fact]
    public async Task large_payload_round_trip()
    {
        StoreOptions(_ => { });

        // Big enough to be TOASTed
        var payload = new byte[5 * 1024 * 1024];
        new Random(6351).NextBytes(payload);

        var file = newFile("big.bin");
        file.BinaryData = payload;
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<StoredFile>(file.Id);
        loaded!.BinaryData!.SequenceEqual(payload).ShouldBeTrue();
    }

    [Fact]
    public async Task load_many_and_linq_queries_carry_the_payload()
    {
        StoreOptions(_ => { });

        var files = new[] { newFile("a.txt", "A"), newFile("b.txt", "B"), newFile("c.txt", null) };
        theSession.Store(files);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();

        var many = await query.LoadManyAsync<StoredFile>(files.Select(x => x.Id));
        many.Count.ShouldBe(3);
        many.Single(x => x.FileName == "a.txt").BinaryData.ShouldBe(bytes("A"));
        many.Single(x => x.FileName == "c.txt").BinaryData.ShouldBeNull();

        var queried = await query.Query<StoredFile>().Where(x => x.FileName == "b.txt").SingleAsync();
        queried.BinaryData.ShouldBe(bytes("B"));

        var ordered = await query.Query<StoredFile>().OrderBy(x => x.FileName).ToListAsync();
        ordered.Select(x => x.BinaryData).ShouldBe([bytes("A"), bytes("B"), null]);

        var first = await query.Query<StoredFile>().OrderByDescending(x => x.FileName).Skip(1).FirstAsync();
        first.BinaryData.ShouldBe(bytes("B"));

        var streamed = new List<StoredFile>();
        await foreach (var file in query.Query<StoredFile>().OrderBy(x => x.FileName).ToAsyncEnumerable())
        {
            streamed.Add(file);
        }

        streamed[0].BinaryData.ShouldBe(bytes("A"));
    }

    [Fact]
    public async Task a_select_projection_of_the_metadata_never_reads_the_payload()
    {
        StoreOptions(_ => { });

        var file = newFile("projected.txt", "lots of bytes");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();

        #region sample_selecting_binary_document_metadata_only

        // Only the JSON is read; the mt_binary column is never selected
        var names = await query.Query<StoredFile>()
            .Where(x => x.ContentType == "text/plain")
            .Select(x => new FileSummary(x.Id, x.FileName))
            .ToListAsync();

        #endregion

        names.ShouldContain(new FileSummary(file.Id, "projected.txt"));

        query.Query<StoredFile>().Select(x => new FileSummary(x.Id, x.FileName)).ToCommand().CommandText
            .ShouldNotContain("mt_binary");

        // Selecting the whole document reads the column
        query.Query<StoredFile>().ToCommand().CommandText.ShouldContain("mt_binary");
    }

    [Fact]
    public async Task linq_can_filter_on_whether_there_is_a_payload()
    {
        StoreOptions(_ => { });

        var withBytes = newFile("with.txt", "some");
        var without = newFile("without.txt", null);
        theSession.Store(withBytes, without);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();

        #region sample_querying_for_binary_documents_without_a_payload

        // Runs against the mt_binary column: "where d.mt_binary is null"
        var missing = await query.Query<StoredFile>()
            .Where(x => x.BinaryData == null)
            .ToListAsync();

        #endregion

        missing.Select(x => x.Id).ShouldBe([without.Id]);
        query.Query<StoredFile>().Where(x => x.BinaryData == null).ToCommand().CommandText
            .ShouldContain("d.mt_binary is null");

        var present = await query.Query<StoredFile>().Where(x => x.BinaryData != null).ToListAsync();
        present.Select(x => x.Id).ShouldBe([withBytes.Id]);

    }

    [Fact]
    public async Task batched_queries_carry_the_payload()
    {
        StoreOptions(_ => { });

        var one = newFile("one.txt", "1");
        var two = newFile("two.txt", "2");
        theSession.Store(one, two);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var batch = query.CreateBatchQuery();
        var loaded = batch.Load<StoredFile>(one.Id);
        var many = batch.LoadMany<StoredFile>().ById(one.Id, two.Id);
        var queried = batch.Query<StoredFile>().Where(x => x.FileName == "two.txt").ToList();
        await batch.Execute();

        (await loaded)!.BinaryData.ShouldBe(bytes("1"));
        (await many).Count.ShouldBe(2);
        (await queried).Single().BinaryData.ShouldBe(bytes("2"));
    }

    [Fact]
    public async Task compiled_queries_carry_the_payload()
    {
        StoreOptions(_ => { });

        var file = newFile("compiled.txt", "compiled bytes");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var loaded = await query.QueryAsync(new StoredFileByName { FileName = "compiled.txt" });
        loaded.ShouldNotBeNull();
        loaded.BinaryData.ShouldBe(bytes("compiled bytes"));
    }

    [Fact]
    public async Task bulk_insert_writes_the_payload()
    {
        StoreOptions(_ => { });

        var files = Enumerable.Range(0, 50).Select(i => newFile($"bulk-{i}.txt", i % 5 == 0 ? null : $"bulk {i}"))
            .ToArray();

        await theStore.BulkInsertAsync(files);

        await using var query = theStore.QuerySession();
        var loaded = await query.Query<StoredFile>().ToListAsync();
        loaded.Count.ShouldBe(50);
        foreach (var file in loaded)
        {
            var i = int.Parse(file.FileName.Replace("bulk-", "").Replace(".txt", ""));
            if (i % 5 == 0)
            {
                file.BinaryData.ShouldBeNull();
            }
            else
            {
                file.BinaryData.ShouldBe(bytes($"bulk {i}"));
            }
        }

        // Overwriting duplicates through the temp table carries the column too
        files[1].BinaryData = bytes("replaced");
        await theStore.BulkInsertAsync([files[1]], BulkInsertMode.OverwriteExisting);
        (await rawRowAsync<StoredFile>(files[1].Id)).Binary.ShouldBe(bytes("replaced"));
    }

    [Fact]
    public async Task patching_leaves_the_payload_alone()
    {
        StoreOptions(_ => { });

        var file = newFile("patched.txt", "keep me");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        await using (var session = theStore.LightweightSession())
        {
            session.Patch<StoredFile>(file.Id).Set(x => x.FileName, "renamed.txt");
            await session.SaveChangesAsync();
        }

        var (json, binary) = await rawRowAsync<StoredFile>(file.Id);
        json.ShouldContain("renamed.txt");
        json.ShouldNotContain(nameof(IBinaryDocument.BinaryData), Case.Insensitive);
        binary.ShouldBe(bytes("keep me"));
    }

    [Fact]
    public async Task identity_map_returns_the_same_instance_with_the_payload()
    {
        StoreOptions(_ => { });

        var file = newFile("mapped.txt", "mapped");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        await using var session = theStore.IdentitySession();
        var first = await session.LoadAsync<StoredFile>(file.Id);
        var second = await session.Query<StoredFile>().SingleAsync(x => x.Id == file.Id);
        second.ShouldBeSameAs(first);
        second.BinaryData.ShouldBe(bytes("mapped"));
    }

    [Fact]
    public async Task dirty_tracking_saves_a_change_to_the_payload_alone()
    {
        StoreOptions(_ => { });

        var file = newFile("dirty.txt", "before");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        // A new array
        await using (var session = theStore.DirtyTrackedSession())
        {
            var loaded = await session.LoadAsync<StoredFile>(file.Id);
            loaded!.BinaryData = bytes("after");
            await session.SaveChangesAsync();
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("after"));

        // The same array, changed in place
        await using (var session = theStore.DirtyTrackedSession())
        {
            var loaded = await session.LoadAsync<StoredFile>(file.Id);
            loaded!.BinaryData![0] = (byte)'A';
            await session.SaveChangesAsync();
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("After"));

        // Cleared
        await using (var session = theStore.DirtyTrackedSession())
        {
            var loaded = await session.LoadAsync<StoredFile>(file.Id);
            loaded!.BinaryData = null;
            await session.SaveChangesAsync();
        }

        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBeNull();
    }

    [Fact]
    public async Task dirty_tracking_writes_nothing_when_nothing_changed()
    {
        StoreOptions(_ => { });

        var file = newFile("unchanged.txt", "same");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        var before = await lastModifiedAsync(file.Id);

        await using var session = theStore.DirtyTrackedSession();
        var loaded = await session.LoadAsync<StoredFile>(file.Id);
        loaded!.BinaryData = bytes("same"); // equal content in a different array
        await session.SaveChangesAsync();

        (await lastModifiedAsync(file.Id)).ShouldBe(before);
    }

    private async Task<object> lastModifiedAsync(Guid id)
    {
        var table = theStore.Options.Storage.MappingFor(typeof(StoredFile)).TableName.QualifiedName;

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select mt_last_modified from {table} where id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task dirty_tracking_follows_the_payload_after_a_save()
    {
        StoreOptions(_ => { });

        var file = newFile("tracked.txt", "one");

        await using var session = theStore.DirtyTrackedSession();
        session.Store(file);
        await session.SaveChangesAsync();

        // The re-baseline after the save tracks the stored document, payload included
        file.BinaryData = bytes("two");
        await session.SaveChangesAsync();
        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("two"));

        file.BinaryData = bytes("three");
        await session.SaveChangesAsync();
        (await rawRowAsync<StoredFile>(file.Id)).Binary.ShouldBe(bytes("three"));
    }

    [Fact]
    public async Task soft_deleted_binary_documents_keep_their_payload()
    {
        StoreOptions(opts => opts.Schema.For<StoredFile>().SoftDeleted());

        var file = newFile("deleted.txt", "still here");
        theSession.Store(file);
        await theSession.SaveChangesAsync();

        await using (var session = theStore.LightweightSession())
        {
            session.Delete<StoredFile>(file.Id);
            await session.SaveChangesAsync();
        }

        await using (var query = theStore.QuerySession())
        {
            (await query.Query<StoredFile>().Where(x => x.Id == file.Id).ToListAsync()).ShouldBeEmpty();

            var deleted = await query.Query<StoredFile>().Where(x => x.IsDeleted() && x.Id == file.Id).SingleAsync();
            deleted.BinaryData.ShouldBe(bytes("still here"));
        }

        await using (var session = theStore.LightweightSession())
        {
            session.UndoDeleteWhere<StoredFile>(x => x.Id == file.Id);
            await session.SaveChangesAsync();
        }

        await using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<StoredFile>(file.Id))!.BinaryData.ShouldBe(bytes("still here"));
        }
    }

    [Fact]
    public async Task conjoined_tenancy_keeps_each_tenants_payload()
    {
        StoreOptions(opts => opts.Schema.For<StoredFile>().MultiTenanted());

        var id = Guid.NewGuid();

        await using (var red = theStore.LightweightSession("red"))
        {
            red.Store(new StoredFile { Id = id, FileName = "shared.txt", BinaryData = bytes("red") });
            await red.SaveChangesAsync();
        }

        await using (var blue = theStore.LightweightSession("blue"))
        {
            blue.Store(new StoredFile { Id = id, FileName = "shared.txt", BinaryData = bytes("blue") });
            await blue.SaveChangesAsync();
        }

        await using (var red = theStore.QuerySession("red"))
        {
            (await red.LoadAsync<StoredFile>(id))!.BinaryData.ShouldBe(bytes("red"));
            (await red.Query<StoredFile>().SingleAsync()).BinaryData.ShouldBe(bytes("red"));
        }

        await using (var blue = theStore.QuerySession("blue"))
        {
            (await blue.LoadAsync<StoredFile>(id))!.BinaryData.ShouldBe(bytes("blue"));
        }

        await theStore.BulkInsertAsync("green", [new StoredFile { Id = id, FileName = "shared.txt", BinaryData = bytes("green") }]);
        await using (var green = theStore.QuerySession("green"))
        {
            (await green.LoadAsync<StoredFile>(id))!.BinaryData.ShouldBe(bytes("green"));
        }
    }

    [Theory]
    [SessionTypes]
    public async Task works_with_numeric_revisions(DocumentTracking tracking)
    {
        StoreOptions(_ => { });

        var doc = new RevisionedFile { Id = Guid.NewGuid(), Name = "rev", BinaryData = bytes("r1") };
        theSession.Store(doc);
        await theSession.SaveChangesAsync();

        var session = openSession(tracking);
        var loaded = await session.LoadAsync<RevisionedFile>(doc.Id);
        loaded!.Version.ShouldBe(1);
        loaded.BinaryData.ShouldBe(bytes("r1"));

        loaded.BinaryData = bytes("r2");
        loaded.Version = 0; // let the store assign the next revision
        session.Store(loaded);
        await session.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var reloaded = await query.LoadAsync<RevisionedFile>(doc.Id);
        reloaded!.Version.ShouldBe(2);
        reloaded.BinaryData.ShouldBe(bytes("r2"));
    }

    [Fact]
    public async Task works_with_optimistic_concurrency()
    {
        StoreOptions(_ => { });

        var doc = new VersionedFile { Id = Guid.NewGuid(), Name = "ver", BinaryData = bytes("v1") };
        theSession.Store(doc);
        await theSession.SaveChangesAsync();

        await using var session = theStore.LightweightSession();
        var loaded = await session.LoadAsync<VersionedFile>(doc.Id);
        loaded!.Version.ShouldNotBe(Guid.Empty);
        loaded.BinaryData = bytes("v2");
        session.Store(loaded);
        await session.SaveChangesAsync();

        (await rawRowAsync<VersionedFile>(doc.Id)).Binary.ShouldBe(bytes("v2"));
    }

    [Fact]
    public async Task works_with_a_string_identity()
    {
        StoreOptions(_ => { });

        var doc = new NamedBlob { Id = "blobs/one", BinaryData = bytes("named") };
        theSession.Store(doc);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<NamedBlob>("blobs/one"))!.BinaryData.ShouldBe(bytes("named"));
    }

    [Fact]
    public async Task hierarchies_store_the_payload_on_the_root_table()
    {
        StoreOptions(opts => opts.Schema.For<Attachment>().AddSubClass<ImageAttachment>());

        var image = new ImageAttachment { Id = Guid.NewGuid(), Name = "cat.png", Width = 10, BinaryData = bytes("png") };
        var plain = new Attachment { Id = Guid.NewGuid(), Name = "notes.txt", BinaryData = bytes("txt") };
        theSession.Store(image);
        theSession.Store(plain);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();

        var loadedImage = await query.LoadAsync<ImageAttachment>(image.Id);
        loadedImage!.Width.ShouldBe(10);
        loadedImage.BinaryData.ShouldBe(bytes("png"));

        var all = await query.Query<Attachment>().OrderBy(x => x.Name).ToListAsync();
        all.Count.ShouldBe(2);
        all[0].ShouldBeOfType<ImageAttachment>().BinaryData.ShouldBe(bytes("png"));
        all[1].BinaryData.ShouldBe(bytes("txt"));

        (await query.Query<ImageAttachment>().SingleAsync()).BinaryData.ShouldBe(bytes("png"));
    }

    [Fact]
    public void a_sub_class_cannot_be_binary_under_a_root_that_is_not()
    {
        var ex = Should.Throw<InvalidDocumentException>(() =>
        {
            StoreOptions(opts => opts.Schema.For<PlainRoot>().AddSubClass<BinarySubClass>());
            _ = theStore.Options.Storage.MappingFor(typeof(PlainRoot)).Schema.Table;
        });

        ex.Message.ShouldContain(nameof(BinarySubClass));
        ex.Message.ShouldContain(nameof(IBinaryDocument));
    }

    [Fact]
    public async Task include_carries_the_payload_of_the_included_document()
    {
        StoreOptions(opts => opts.Schema.For<FileReference>().ForeignKey<StoredFile>(x => x.FileId));

        var file = newFile("included.txt", "included");
        var reference = new FileReference { Id = Guid.NewGuid(), FileId = file.Id };
        theSession.Store(file);
        theSession.Store(reference);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        StoredFile? included = null;
        var references = await query.Query<FileReference>()
            .Include<StoredFile>(x => x.FileId, x => included = x)
            .ToListAsync();

        references.Count.ShouldBe(1);
        included.ShouldNotBeNull();
        included.BinaryData.ShouldBe(bytes("included"));
    }

    [Fact]
    public async Task the_column_is_added_to_an_existing_table_by_a_migration()
    {
        // The same table, before its document type implemented IBinaryDocument
        StoreOptions(opts => opts.Schema.For<FileBeforeBinary>().DocumentAlias("migrated_file"));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var existingId = Guid.NewGuid();
        theSession.Store(new FileBeforeBinary { Id = existingId, FileName = "old.txt" });
        await theSession.SaveChangesAsync();

        var store = SeparateStore(opts =>
        {
            opts.DatabaseSchemaName = SchemaName;
            opts.Schema.For<StoredFile>().DocumentAlias("migrated_file");
        });

        var table = store.Options.Storage.MappingFor(typeof(StoredFile)).TableName;
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "select data_type from information_schema.columns where table_schema = @schema and table_name = @table and column_name = 'mt_binary'",
                conn);
            cmd.Parameters.AddWithValue("schema", table.Schema);
            cmd.Parameters.AddWithValue("table", table.Name);
            (await cmd.ExecuteScalarAsync()).ShouldBe("bytea");
        }

        await using (var session = store.LightweightSession())
        {
            var existing = await session.LoadAsync<StoredFile>(existingId);
            existing!.FileName.ShouldBe("old.txt");
            existing.BinaryData.ShouldBeNull();

            existing.BinaryData = bytes("added later");
            session.Store(existing);
            await session.SaveChangesAsync();
        }

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<StoredFile>(existingId))!.BinaryData.ShouldBe(bytes("added later"));
        }
    }

    [Fact]
    public void the_mapping_has_the_column_only_for_a_binary_document()
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<StoredFile>();
            opts.Schema.For<FileBeforeBinary>();
        });

        var binary = theStore.Options.Storage.MappingFor(typeof(StoredFile));
        binary.StoresBinaryData.ShouldBeTrue();
        binary.Schema.Table.HasColumn("mt_binary").ShouldBeTrue();

        var plain = theStore.Options.Storage.MappingFor(typeof(FileBeforeBinary));
        plain.StoresBinaryData.ShouldBeFalse();
        plain.Schema.Table.HasColumn("mt_binary").ShouldBeFalse();
    }
}

public record FileSummary(Guid Id, string FileName);

[JsonSerializable(typeof(StoredFile))]
internal partial class BinaryDocumentsJsonContext: JsonSerializerContext;

public class StoredFileByName: ICompiledQuery<StoredFile, StoredFile?>
{
    public string FileName { get; set; } = "";

    public Expression<Func<IMartenQueryable<StoredFile>, StoredFile?>> QueryIs()
    {
        return q => q.FirstOrDefault(x => x.FileName == FileName);
    }
}

public class FileBeforeBinary
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = "";
}

public class RevisionedFile: IBinaryDocument, IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
    public int Version { get; set; }
}

public class VersionedFile: IBinaryDocument, IVersioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
    public Guid Version { get; set; }
}

public class NamedBlob: IBinaryDocument
{
    public string Id { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

public class Attachment: IBinaryDocument
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

public class ImageAttachment: Attachment
{
    public int Width { get; set; }
}

public class PlainRoot
{
    public Guid Id { get; set; }
}

public class BinarySubClass: PlainRoot, IBinaryDocument
{
    public byte[]? BinaryData { get; set; }
}

public class FileReference
{
    public Guid Id { get; set; }
    public Guid FileId { get; set; }
}
