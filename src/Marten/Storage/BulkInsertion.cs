using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using JasperFx;
using JasperFx.Core.Reflection;
using Marten.Internal.Sessions;
using Marten.Internal.Sessions.Rls;
using Marten.Internal.Storage;
using Marten.Schema.BulkLoading;
using Npgsql;
using Weasel.Postgresql;
using Weasel.Core;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Storage;

internal class BulkInsertion: IDisposable
{
    private readonly Tenant _tenant;
    private readonly string? _rlsSettingName;

    public BulkInsertion(Tenant tenant, StoreOptions options)
    {
        _tenant = tenant;
        Serializer = options.Serializer();
        _rlsSettingName = options.RlsTenantSessionSetting;
    }

    private Task applyRlsIfEnabledAsync(NpgsqlConnection conn, CancellationToken cancellation)
    {
        return _rlsSettingName is null
            ? Task.CompletedTask
            : RlsSessionVariableApplier.ApplyAsync(conn, _rlsSettingName, _tenant.TenantId, cancellation);
    }

    public ISerializer Serializer { get; }

    public void Dispose()
    {
    }

    public async Task BulkInsertAsync<T>(IReadOnlyCollection<T> documents, BulkInsertMode mode, int batchSize,
        CancellationToken cancellation) where T : notnull
    {
        if (typeof(T) == typeof(object))
        {
            await BulkInsertDocumentsAsync(documents.OfType<object>(), mode, batchSize, cancellation)
                .ConfigureAwait(false);
        }
        else
        {
            await _tenant.Database.EnsureStorageExistsAsync(typeof(T), cancellation).ConfigureAwait(false);

            await using var conn = _tenant.Database.CreateConnection();
            await conn.OpenAsync(cancellation).ConfigureAwait(false);
            await applyRlsIfEnabledAsync(conn, cancellation).ConfigureAwait(false);

            var tx = await conn.BeginTransactionAsync(cancellation).ConfigureAwait(false);
            try
            {
                await bulkInsertDocumentsAsync(documents, batchSize, conn, mode, cancellation).ConfigureAwait(false);

                await tx.CommitAsync(cancellation).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // #6074: a failed rollback must not replace the failure being rethrown
                await tx.RollbackAfterFailureAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    public async Task BulkInsertEnlistTransactionAsync<T>(IReadOnlyCollection<T> documents, Transaction transaction,
        BulkInsertMode mode, int batchSize, CancellationToken cancellation) where T : notnull
    {
        if (typeof(T) == typeof(object))
        {
            await BulkInsertDocumentsEnlistTransactionAsync(documents.OfType<object>(), transaction, mode, batchSize,
                cancellation).ConfigureAwait(false);
        }
        else
        {
            await _tenant.Database.EnsureStorageExistsAsync(typeof(T), cancellation).ConfigureAwait(false);
            await using var conn = _tenant.Database.CreateConnection();
            await conn.OpenAsync(cancellation).ConfigureAwait(false);
            await applyRlsIfEnabledAsync(conn, cancellation).ConfigureAwait(false);
            conn.EnlistTransaction(transaction);
            await bulkInsertDocumentsAsync(documents, batchSize, conn, mode, cancellation).ConfigureAwait(false);
        }
    }

    private static Type[] documentTypes(IEnumerable<object> documents)
    {
        return documents.Where(x => x != null)
            .GroupBy(x => x.GetType())
            .Select(x => x.Key)
            .ToArray();
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    private static IBulkInserter[] bulkInserters(IEnumerable<object> documents)
    {
        return documents.Where(x => x != null)
            .GroupBy(x => x.GetType())
            .Select(group => typeof(BulkInserter<>).CloseAndBuildAs<IBulkInserter>(group, group.Key))
            .ToArray();
    }

    public async Task BulkInsertDocumentsAsync(IEnumerable<object> documents, BulkInsertMode mode, int batchSize,
        CancellationToken cancellation)
    {
        var groups = bulkInserters(documents);

        await using var conn = _tenant.Database.CreateConnection();

        await conn.OpenAsync(cancellation).ConfigureAwait(false);
        await applyRlsIfEnabledAsync(conn, cancellation).ConfigureAwait(false);
        var tx = await conn.BeginTransactionAsync(cancellation).ConfigureAwait(false);

        try
        {
            foreach (var group in groups)
                await group.BulkInsertAsync(batchSize, conn, this, mode, cancellation).ConfigureAwait(false);

            await tx.CommitAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // #6074: a failed rollback must not replace the failure being rethrown
            await tx.RollbackAfterFailureAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task BulkInsertDocumentsEnlistTransactionAsync(
        IEnumerable<object> documents,
        Transaction transaction,
        BulkInsertMode mode,
        int batchSize,
        CancellationToken cancellation
    )
    {
        var groups = bulkInserters(documents);
        var types = documentTypes(documents);

        // this needs to be done before open connection
        foreach (var type in types)
            await _tenant.Database.EnsureStorageExistsAsync(type, cancellation).ConfigureAwait(false);

        await using var conn = _tenant.Database.CreateConnection();
        await conn.OpenAsync(cancellation).ConfigureAwait(false);
        await applyRlsIfEnabledAsync(conn, cancellation).ConfigureAwait(false);
        conn.EnlistTransaction(transaction);

        foreach (var group in groups)
            await group.BulkInsertAsync(batchSize, conn, this, mode, cancellation).ConfigureAwait(false);
    }

    private async Task bulkInsertDocumentsAsync<T>(IReadOnlyCollection<T> documents, int batchSize,
        NpgsqlConnection conn, BulkInsertMode mode, CancellationToken cancellation) where T : notnull
    {
        await _tenant.Database.EnsureStorageExistsAsync(typeof(T), cancellation).ConfigureAwait(false);

        // Bulk loading is Marten/Postgres-specific (#4821): the neutral provider carries no loader.
        var provider = (MartenDocumentProvider<T>)_tenant.Database.Providers.StorageFor<T>();
        var loader = provider.BulkLoader;

        if (mode != BulkInsertMode.InsertsOnly)
        {
            var sql = loader.CreateTempTableForCopying();
            await conn.CreateCommand(sql).ExecuteNonQueryAsync(cancellation).ConfigureAwait(false);
        }

        if (documents.Count <= batchSize)
        {
            await loadDocumentsAsync(documents, loader, mode, conn, cancellation).ConfigureAwait(false);
        }
        else
        {
            var batch = new List<T>(batchSize);

            foreach (var document in documents)
            {
                batch.Add(document);

                if (batch.Count < batchSize)
                {
                    continue;
                }

                await loadDocumentsAsync(batch, loader, mode, conn, cancellation).ConfigureAwait(false);
                batch.Clear();
            }

            await loadDocumentsAsync(batch, loader, mode, conn, cancellation).ConfigureAwait(false);
        }

        if (mode == BulkInsertMode.IgnoreDuplicates)
        {
            var copy = loader.CopyNewDocumentsFromTempTable();

            await conn.CreateCommand(copy).ExecuteNonQueryAsync(cancellation).ConfigureAwait(false);
        }
        else if (mode == BulkInsertMode.OverwriteExisting)
        {
            var overwrite = loader.OverwriteDuplicatesFromTempTable();
            var copy = loader.CopyNewDocumentsFromTempTable();

            await conn.CreateCommand(overwrite + ";" + copy)
                .ExecuteNonQueryAsync(cancellation).ConfigureAwait(false);
        }
        else if (mode == BulkInsertMode.OverwriteIfVersionMatches)
        {
            var overwrite = loader.OverwriteDuplicatesFromTempTableWithVersionCheck();
            var copy = loader.CopyNewDocumentsFromTempTable();

            await conn.CreateCommand(overwrite + ";" + copy)
                .ExecuteNonQueryAsync(cancellation).ConfigureAwait(false);
        }
    }

    private async Task loadDocumentsAsync<T>(IReadOnlyCollection<T> documents, IBulkLoader<T> loader,
        BulkInsertMode mode, NpgsqlConnection conn, CancellationToken cancellation)
    {
        if (mode == BulkInsertMode.InsertsOnly)
        {
            try
            {
                await loader.LoadAsync(_tenant, Serializer, conn, documents, cancellation).ConfigureAwait(false);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // #6445: the same exception a session's Insert raises for a document that already exists, as the
                // rebuild's bulk copy does. COPY reports the violation for the whole stream, so the document's id is
                // only in PostgreSQL's error detail, when the connection includes it.
                throw new DocumentAlreadyExistsException(e, typeof(T), e.Detail ?? $"(bulk insert, constraint {e.ConstraintName})");
            }
        }
        else
        {
            await loader.LoadIntoTempTableAsync(_tenant, Serializer, conn, documents, cancellation)
                .ConfigureAwait(false);
        }
    }

    internal interface IBulkInserter
    {
        Task BulkInsertAsync(int batchSize, NpgsqlConnection conn, BulkInsertion bulkInsertion, BulkInsertMode mode,
            CancellationToken cancellation);
    }

    internal class BulkInserter<T>: IBulkInserter where T : notnull
    {
        private readonly T[] _documents;

        public BulkInserter(IEnumerable<object> documents)
        {
            _documents = documents.OfType<T>().ToArray();
        }

        public async Task BulkInsertAsync(int batchSize, NpgsqlConnection conn, BulkInsertion parent,
            BulkInsertMode mode,
            CancellationToken cancellation)
        {
            await parent._tenant.Database.EnsureStorageExistsAsync(typeof(T), cancellation).ConfigureAwait(false);
            await parent.bulkInsertDocumentsAsync(_documents, batchSize, conn, mode, cancellation)
                .ConfigureAwait(false);
        }
    }
}
