using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using Marten.Internal.Storage;
using Marten.Schema.BulkLoading;
using Marten.Storage;
using Npgsql;

namespace Marten.Internal.CodeGeneration;

public abstract class BulkLoader<T, TId>: IBulkLoader<T> where TId : notnull where T : notnull
{
    private readonly IDocumentStorage<T, TId> _storage;

    public BulkLoader(IDocumentStorage<T, TId> storage)
    {
        _storage = storage;
    }

    public async Task LoadAsync(Tenant tenant, ISerializer serializer, DbConnection conn,
        IEnumerable<T> documents,
        CancellationToken cancellation)
    {
        // Bulk loading uses the Postgres COPY (binary import) protocol; the neutral IBulkLoader
        // contract takes a DbConnection, so the Postgres loader casts to NpgsqlConnection here.
        await using var writer = await ((NpgsqlConnection)conn).BeginBinaryImportAsync(MainLoaderSql(), cancellation).ConfigureAwait(false);

        foreach (var document in documents)
        {
            _storage.AssignIdentity(document, tenant.TenantId, tenant.Database);
            await writer.StartRowAsync(cancellation).ConfigureAwait(false);
            await LoadRowAsync(writer, document, tenant, serializer, cancellation).ConfigureAwait(false);
        }

        await writer.CompleteAsync(cancellation).ConfigureAwait(false);
    }


    public abstract string CreateTempTableForCopying();

    public async Task LoadIntoTempTableAsync(Tenant tenant, ISerializer serializer, DbConnection conn,
        IEnumerable<T> documents,
        CancellationToken cancellation)
    {
        await using var writer = await ((NpgsqlConnection)conn).BeginBinaryImportAsync(TempLoaderSql(), cancellation).ConfigureAwait(false);
        foreach (var document in documents)
        {
            // #6439: assign an unassigned id here too, as LoadAsync does, or every such document is
            // written under the default id and all but one are lost to the duplicate handling
            _storage.AssignIdentity(document, tenant.TenantId, tenant.Database);
            await writer.StartRowAsync(cancellation).ConfigureAwait(false);
            await LoadTempRowAsync(writer, document, tenant, serializer, cancellation).ConfigureAwait(false);
        }

        await writer.CompleteAsync(cancellation).ConfigureAwait(false);
    }

    public abstract string CopyNewDocumentsFromTempTable();

    public abstract string OverwriteDuplicatesFromTempTable();

    public virtual string OverwriteDuplicatesFromTempTableWithVersionCheck()
    {
        return OverwriteDuplicatesFromTempTable();
    }

    public object GetNullable<TValue>(TValue? value) where TValue : struct
    {
        return value.HasValue ? value.Value : DBNull.Value;
    }

    public int GetEnumIntValue<TEnum>(TEnum? value) where TEnum : struct
    {
        if (value.HasValue)
        {
            return value.Value.As<int>();
        }

        return 0;
    }

    public string GetEnumStringValue<TEnum>(TEnum? value) where TEnum : struct
    {
        if (value.HasValue)
        {
            return value.Value.ToString()!;
        }

        return "EMPTY";
    }

    public abstract Task LoadRowAsync(NpgsqlBinaryImporter writer, T document, Tenant tenant,
        ISerializer serializer, CancellationToken cancellation);

    public virtual Task LoadTempRowAsync(NpgsqlBinaryImporter writer, T document, Tenant tenant,
        ISerializer serializer, CancellationToken cancellation)
    {
        return LoadRowAsync(writer, document, tenant, serializer, cancellation);
    }


    public abstract string MainLoaderSql();
    public abstract string TempLoaderSql();
}
