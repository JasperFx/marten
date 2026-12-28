using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Documents;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Documents;
using Marten.Linq.SoftDeletes;
using Marten.Patching;
using Marten.Schema;
using Marten.Storage;
using Npgsql;

namespace Marten.Testing.Harness;

/// <summary>
/// Marten's implementation of the cross-store <em>document</em> compliance seam (#5216,
/// jasperfx#647).
/// </summary>
/// <remarks>
/// <para>
/// Three members wide, against the nine-plus of <see cref="MartenComplianceFixture" />, and unlike
/// that one it is not generic over Marten's session pair. Both differences are the point rather
/// than an inconsistency: the event surface is largely only reachable through a product's own
/// session type, whereas everything the document suites do runs through
/// <see cref="IDocumentSessionFactory" /> and the three session contracts — which Marten's
/// <c>IDocumentStore</c>, <c>IQuerySession</c>, <c>IDocumentOperations</c> and <c>IDocumentSession</c>
/// now implement directly.
/// </para>
/// <para>
/// <see cref="Sessions" /> being typed as the bare <see cref="IDocumentSessionFactory" /> is what
/// makes that claim load-bearing: if any of these suites ever needed to reach past the contract
/// onto a Marten type, it would not compile.
/// </para>
/// </remarks>
public partial class MartenDocumentComplianceFixture: DocumentStorageComplianceFixture
{
    private DocumentStore _store = null!;

    public override IDocumentSessionFactory Sessions => _store;

    /// <summary>
    /// jasperfx#1469: Marten's own type for an Update of a missing document, as the shared
    /// DocumentWriteContractCompliance update facts assert.
    /// </summary>
    public override Type NonExistentDocumentExceptionType => typeof(Marten.Exceptions.NonExistentDocumentException);

    /// <summary>
    /// jasperfx#819 (#5393). Marten implements Guid optimistic concurrency through the IVersioned
    /// marker and <c>Schema.For&lt;T&gt;().UseOptimisticConcurrency(true)</c>, so
    /// GuidOptimisticConcurrencyCompliance runs rather than skips.
    /// </summary>
    /// <remarks>
    /// Flipping this is only half of the opt-in: the fixture must also replay
    /// <c>DocumentComplianceConfig.OptimisticConcurrencyTypes</c>, which BuildStoreAsync below does.
    /// </remarks>
    public override bool SupportsOptimisticConcurrency => true;

    /// <summary>
    /// #5517 / jasperfx#898. Marten's conjoined tenancy, opted into per document type with
    /// <c>MultiTenanted()</c> — which BuildStoreAsync replays from
    /// <c>DocumentComplianceConfig.ConjoinedDocuments</c>. Flipping this without that replay does not
    /// make the suite skip; it makes its isolation facts fail, because a single-tenanted store folds
    /// both tenants into one row.
    /// </summary>
    /// <summary>
    /// #5517. Marten implements numeric revisions through <c>Schema.For&lt;T&gt;().UseNumericRevisions()</c>
    /// and <c>Metadata.Revision</c>, so the per-tenant revision fact runs rather than skipping.
    /// BuildStoreAsync replays <c>DocumentComplianceConfig.NumericRevisionTypes</c> to match.
    /// </summary>
    /// <remarks>
    /// This one flag gates both the per-tenant revision fact of DocumentConjoinedTenancyCompliance AND the whole
    /// NumericRevisionCompliance suite (enrolled as numeric_revision_compliance in EventSourcingTests). It was
    /// false from marten#5827 until marten#5788, because Store() on an IRevisioned document ignored its Version
    /// and the suite failed 6 of its 9 facts.
    /// </remarks>
    public override bool SupportsNumericRevisions => true;

    /// <summary>
    /// #6341 (jasperfx#1453). DateOnly ids, raw and wrapped: a <c>date</c> id column, assigned and never generated.
    /// </summary>
    public override bool SupportsDateOnlyIds => true;

    /// <summary>
    /// #6351. IBinaryDocument: the payload in the mt_binary bytea column, out of the JSON, back on every load.
    /// </summary>
    public override bool SupportsBinaryDocuments => true;

    /// <summary>
    /// jasperfx#1474. Marten's <c>Patch&lt;T&gt;</c> extensions hand back the shared <c>IPatchExpression&lt;T&gt;</c>,
    /// including the element-predicate overloads.
    /// </summary>
    public override bool SupportsPatching => true;

    public override bool SupportsPatchingByElementPredicate => true;

    /// <summary>
    /// jasperfx#1498 (JasperFx 3.37.0). A patch Remove() from an array member the stored document does not have
    /// leaves the document unchanged, the member still absent (marten#6407).
    /// </summary>
    public override bool PatchRemoveLeavesAnAbsentMemberAbsent => true;

    /// <summary>
    /// JasperFx 3.37.0. The element-predicate Remove() honours RemoveAction: RemoveFirst (the default) takes the first
    /// match, RemoveAll every match (marten#6406).
    /// </summary>
    public override bool PatchRemoveByPredicateHonoursRemoveAction => true;

    public override IPatchExpression<T> Patch<T>(IDocumentSessionOperations session, object id)
    {
        var operations = (IDocumentOperations)session;
        return id switch
        {
            Guid guid => operations.Patch<T>(guid),
            string text => operations.Patch<T>(text),
            int number => operations.Patch<T>(number),
            long number => operations.Patch<T>(number),
            _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Marten patches by Guid, string, int or long")
        };
    }

    public override IPatchExpression<T> PatchWhere<T>(IDocumentSessionOperations session,
        Expression<Func<T, bool>> filter)
        => ((IDocumentOperations)session).Patch(filter);

    /// <summary>jasperfx#1471. int, long and string strong-typed ids, the numeric ones assigned through HiLo.</summary>
    public override bool SupportsStrongTypedNumericAndStringIds => true;

    public override bool SupportsNumericIdentityAssignment => true;

    /// <summary>
    /// jasperfx#1471. Loading by an identity of the wrong type (the wrapped primitive instead of the strong-typed id)
    /// raises Marten's own <c>DocumentIdTypeMismatchException</c>, which derives from <c>MartenException</c>.
    /// </summary>
    public override Type? DocumentIdTypeMismatchExceptionType => typeof(Marten.Exceptions.DocumentIdTypeMismatchException);

    public override bool SupportsConjoinedDocuments => true;

    /// <summary>
    /// #5543 / jasperfx#870. Marten's <c>DocumentStore</c> implements both halves of the diagnostics
    /// contract, so <c>DocumentStoreDiagnosticsCompliance</c> runs rather than skipping.
    /// </summary>
    public override bool SupportsDocumentDiagnostics => true;

    public override IDocumentStoreDiagnostics DocumentDiagnostics => _store;

    public override bool SupportsDocumentDiagnosticWrites => true;

    public override IDocumentStoreDiagnosticsWriter DocumentDiagnosticsWriter => _store;

    /// <summary>
    /// jasperfx#869. Marten applies <c>Where</c> / <c>OrderBy</c> through its own LINQ provider, so the
    /// criteria facts run — and the "refused, not ignored" fact, which holds a store WITHOUT predicate
    /// support to refusing, skips.
    /// </summary>
    public override bool SupportsDocumentDiagnosticCriteria => true;

    /// <summary>
    /// #5544 / jasperfx#928. This fixture builds a single-database conjoined store, which is the shape
    /// Marten reads every tenant from: dropping the <c>tenant_id</c> predicate answers all of them in one
    /// query, ordered by tenant then id so paging cannot repeat a row.
    /// </summary>
    /// <remarks>
    /// A store spanning several databases is REFUSED rather than answered from the default one — see
    /// <c>allTenantsDatabase</c>. That refusal is the contract, not a gap being hidden: returning the
    /// default tenant's rows as though they were every tenant's is the one failure the flag exists to
    /// prevent, and a console cannot tell it apart from a store with a single tenant.
    /// </remarks>
    public override bool SupportsDocumentDiagnosticAllTenants => true;

    /// <summary>
    /// #5543. Marten soft-deletes per document type through <c>Schema.For&lt;T&gt;().SoftDeleted()</c>, which
    /// BuildStoreAsync replays from <c>DocumentComplianceConfig.SoftDeletedDocuments</c>. Flipping this
    /// without that replay does not make the soft-delete facts skip — it hard-deletes the rows and every one
    /// of them fails.
    /// </summary>
    public override bool SupportsSoftDeletedDocuments => true;

    /// <summary>
    /// #5543. Marten keeps a sub-class in its root's table with an <c>mt_doc_type</c> discriminator, opted
    /// into with <c>Schema.For&lt;TRoot&gt;().AddSubClass&lt;TSub&gt;()</c> — replayed from
    /// <c>DocumentComplianceConfig.SubClasses</c>. Same warning as above: without the replay each sub-class
    /// gets its own table and "filter to the requested type" has nothing to exclude, so the facts fail
    /// rather than skip.
    /// </summary>
    public override bool SupportsDocumentHierarchies => true;

    /// <summary>
    /// jasperfx#1488: DocumentForeignKeyCompliance. BuildStoreAsync replays ForeignKeys and ExternalForeignKeys the
    /// way Schema.For&lt;T&gt;().ForeignKey(...) declares them.
    /// </summary>
    public override bool SupportsDocumentForeignKeys => true;

    public override bool SupportsExternalTableForeignKeys => true;

    public override bool SupportsForeignKeyOnIdentity => true;

    /// <summary>
    /// A Postgres foreign key violation reaches the caller wrapped in Marten's own command exception.
    /// </summary>
    public override Type ForeignKeyViolationExceptionType => typeof(Marten.Exceptions.MartenCommandException);

    private readonly Dictionary<string, string> _externalKeyColumns = new();

    public override async Task InsertExternalRowsAsync(string tableName, params int[] keys)
    {
        var column = _externalKeyColumns[tableName];
        var schema = _store.Options.DatabaseSchemaName;

        await using var conn = new NpgsqlConnection(ConnectionSource.ComplianceConnectionString);
        await conn.OpenAsync(Cancellation).ConfigureAwait(false);
        foreach (var key in keys)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"insert into {schema}.{tableName} ({column}) values (@key) on conflict do nothing";
            cmd.Parameters.AddWithValue("key", key);
            await cmd.ExecuteNonQueryAsync(Cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #5517. Separate gate from <see cref="SupportsConjoinedDocuments" /> on purpose — a store can
    /// have conjoined storage and no cross-tenant escape — and Marten has both.
    /// </summary>
    public override bool SupportsCrossTenantQueries => true;

    /// <summary>
    /// #6367 (jasperfx#1202). Marten's sessions forward the contract's <c>ForTenant(string)</c> to their own.
    /// </summary>
    public override bool SupportsTenantScopedWrites => true;

    /// <summary>
    /// #6367. <c>Schema.For&lt;T&gt;().Metadata(m =&gt; m.Version.MapTo(...))</c> (or <c>m.Revision</c>) maps the
    /// concurrency version onto a document member; BuildStoreAsync replays
    /// <c>DocumentComplianceConfig.MappedVersionMembers</c> the same way.
    /// </summary>
    public override bool SupportsMappedConcurrencyMember => true;

    /// <summary>
    /// jasperfx#1059 (#5740). Marten's <c>DocumentStore</c> restores a soft-deleted document through
    /// <c>UndoDeleteWhere</c> plus a re-store in one session, which is what gives the restored row a new version.
    /// </summary>
    public override bool SupportsDocumentUndelete => true;

    /// <summary>
    /// jasperfx#1058 (#5740). <c>QueryDocumentsAsync</c> orders by <c>mt_last_modified</c>, a numeric
    /// revision or <c>mt_created_at</c>, and refuses the ones the mapping cannot answer -- a Guid version,
    /// an untracked created time -- rather than ignoring them.
    /// </summary>
    public override bool SupportsDocumentMetadataOrdering => true;

    /// <summary>
    /// jasperfx#785 (#5740). Marten's four soft-delete marker methods, <c>UndoDeleteWhere</c> and
    /// <c>HardDeleteWhere</c>, reached through the three seam members below.
    /// </summary>
    public override bool SupportsSoftDeleteOperators => true;

    /// <summary>
    /// Marten's load by id has never applied the soft-delete filter: it returns the row, with
    /// <c>ISoftDeleted</c> members reporting it deleted, as the soft-delete docs describe. The suite pins
    /// that answer for Marten rather than skipping the facts.
    /// </summary>
    public override bool LoadExcludesSoftDeletedDocuments => false;

    /// <summary>
    /// jasperfx#785 (#5740). <c>TrackedPolicy</c> maps an <c>ITracked</c> document's members onto the
    /// correlation id, causation id and last-modified-by metadata, which a session stamps from its
    /// <c>IMetadataContext</c> on every save.
    /// </summary>
    public override bool SupportsTrackedDocuments => true;

    /// <summary>
    /// jasperfx#1070. <c>DocumentTypesAsync</c> fills <c>DocumentTypeRef.IsSoftDeleted</c> from the mapping's
    /// <c>DeleteStyle</c>, and a sub-class reports its root's.
    /// </summary>
    public override bool ReportsDocumentDeleteStyle => true;

    /// <summary>
    /// jasperfx#1071. <c>PreviewDocumentJsonAsync</c> runs the save's own deserialize and id check, then
    /// re-serializes with the store's serializer, without opening a session.
    /// </summary>
    public override bool SupportsDocumentWritePreview => true;

    /// <summary>
    /// jasperfx#1077 (marten#5768). A CorrelationId / CausationId / LastModifiedBy filter on a type whose table
    /// does not capture the column is refused through <c>AssertMetadataFiltersAreCaptured</c>; it used to be
    /// skipped, returning the unfiltered page.
    /// </summary>
    public override bool RefusesUncapturedMetadataFilters => true;

    /// <summary>
    /// jasperfx#1078 (marten#5768). <c>ExplainDocumentQueryAsync</c> runs the read's own page statement under
    /// <c>EXPLAIN (ANALYZE, FORMAT JSON)</c> in a read-only transaction that is rolled back.
    /// </summary>
    public override bool SupportsDocumentQueryExplain => true;

    /// <summary>
    /// jasperfx#1319 (marten#6208). <c>DescribeIndexUsageAsync</c> reads <c>pg_stat_all_indexes</c>, <c>pg_index</c>
    /// and <c>pg_stat_database.stats_reset</c>.
    /// </summary>
    public override bool SupportsDocumentIndexUsage => true;

    // jasperfx#1473: the shared LINQ suites. Flags left false, with what Marten does instead:
    //   SupportsLinqLast              -- Last()/LastOrDefault() throw NotSupportedException (last_operator.cs)
    //   ComposesRepeatedPaging        -- Take(4).Take(8) returns 8 rows, the later operator wins (Bug_261, marten#6386)
    //   SupportsDistinctByOnDocuments -- DistinctBy over whole documents is refused; Select first (#4565)
    //   LinqFollowsCSharpNullSemantics -- != and negated comparisons on nullable numbers and strings drop the null
    //                                    rows (SQL semantics); only a nullable bool keeps them (marten#6391, a design decision)
    public override bool SupportsLinqTerminators => true;

    public override ComplianceLinqTerminators LinqTerminators { get; } = new MartenLinqTerminators();

    public override bool RefusesUntranslatableLinqExpressions => true;

    public override bool SupportsCaseSensitiveStringComparison => true;

    public override bool SupportsStringComparisonOverloads => true;

    public override bool SupportsChildCollectionOperators => true;

    public override bool SupportsLinqGroupBy => true;

    public override bool SupportsLinqJoins => true;

    public override bool SupportsWhereAfterSelect => true;

    public override bool SupportsDistinctByAfterSelect => true;

    public override bool SupportsComputedAggregateSelectors => true;

    public override bool SupportsAggregatesOverJoins => true;

    /// <summary>
    /// marten#6390: Year, Month, Day, Hour, Minute and Second of DateTime, DateTimeOffset (at its own offset), DateOnly
    /// and TimeOnly members translate to extract().
    /// </summary>
    public override bool SupportsDatePartMembers => true;

    /// <summary>
    /// marten#6390: SelectMany(collection, (x, c) =&gt; ...) explodes rows of the parent beside each element and
    /// projects them through the rewritten result selector.
    /// </summary>
    public override bool SupportsSelectManyResultSelectors => true;

    /// <summary>marten#6386: a Where, OrderBy, Distinct or predicate terminator after Take/Skip applies to the page.</summary>
    public override bool SupportsOperatorsAfterPaging => true;

    /// <summary>marten#6387: Sum/Min/Max/Average drop an ordering, and aggregate a CTE of a page.</summary>
    public override bool SupportsAggregatesOverOrderedOrPagedQueries => true;

    /// <summary>marten#6388: an OrderBy between GroupBy and Select orders the groups.</summary>
    public override bool SupportsOrderingGroupsBeforeTheSelect => true;

    /// <summary>marten#6388: a filtered Count(predicate) in a HAVING filters the groups.</summary>
    public override bool SupportsCountPredicatesInHaving => true;

    /// <summary>
    /// marten#6389 (jasperfx#1490): a Where, Count(predicate) or Any(predicate) after an anonymous-type or
    /// object-initializer Select filters on the projected members.
    /// </summary>
    public override bool SupportsWhereAfterAnonymousSelect => true;

    /// <summary>
    /// jasperfx#1488: Metadata(m =&gt; m.X.MapTo(...)) for every column the suite names. Replayed in
    /// <see cref="BuildStoreAsync" />.
    /// </summary>
    public override bool SupportsMappedMetadataMembers => true;

    /// <summary>
    /// jasperfx#1488: Marten's ModifiedSince / ModifiedBefore / CreatedSince / CreatedBefore markers.
    /// </summary>
    public override bool SupportsMetadataTimestampQueries => true;

    public override IQueryable<T> ApplyMetadataTimestampFilter<T>(IQueryable<T> query, ComplianceTimestampFilter filter,
        DateTimeOffset instant)
    {
        var method = filter switch
        {
            ComplianceTimestampFilter.ModifiedSince => typeof(Marten.Linq.LastModified.LastModifiedExtensions)
                .GetMethod(nameof(Marten.Linq.LastModified.LastModifiedExtensions.ModifiedSince)),
            ComplianceTimestampFilter.ModifiedBefore => typeof(Marten.Linq.LastModified.LastModifiedExtensions)
                .GetMethod(nameof(Marten.Linq.LastModified.LastModifiedExtensions.ModifiedBefore)),
            ComplianceTimestampFilter.CreatedSince => typeof(Marten.Linq.CreatedAt.CreatedAtExtensions)
                .GetMethod(nameof(Marten.Linq.CreatedAt.CreatedAtExtensions.CreatedSince)),
            ComplianceTimestampFilter.CreatedBefore => typeof(Marten.Linq.CreatedAt.CreatedAtExtensions)
                .GetMethod(nameof(Marten.Linq.CreatedAt.CreatedAtExtensions.CreatedBefore)),
            _ => throw new ArgumentOutOfRangeException(nameof(filter))
        };

        // x => x.ModifiedSince(instant), built by hand: the markers extend object, and a lambda over an open T would
        // box the document through a Convert node rather than pass it straight to the marker.
        var x = Expression.Parameter(typeof(T), "x");
        var call = Expression.Call(method!, x, Expression.Constant(instant));
        return query.Where(Expression.Lambda<Func<T, bool>>(call, x));
    }

    /// <summary>jasperfx#1488: IDocumentSession.SetHeader, read back through IMetadataContext.Headers.</summary>
    public override bool SupportsSessionHeaders => true;

    public override void SetSessionHeader(IDocumentSessionOperations session, string key, object value)
        => ((IDocumentSession)session).SetHeader(key, value);

    /// <summary>
    /// Marten's own asynchronous terminators, called through <see cref="QueryableExtensions" /> by name so the shared
    /// contract's same-named terminators cannot be picked instead.
    /// </summary>
#pragma warning disable CS8714 // the shared seam leaves the member type unconstrained; Marten's AverageAsync asks notnull
    private sealed class MartenLinqTerminators: ComplianceLinqTerminators
    {
        public override Task<T> FirstAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => QueryableExtensions.FirstAsync(queryable, token);

        public override Task<T> SingleAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => QueryableExtensions.SingleAsync(queryable, token);

        public override Task<T?> SingleOrDefaultAsync<T>(IQueryable<T> queryable, CancellationToken token)
            where T : default
            => QueryableExtensions.SingleOrDefaultAsync(queryable, token);

        public override Task<long> LongCountAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => QueryableExtensions.LongCountAsync(queryable, token);

        public override Task<TResult> SumAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => QueryableExtensions.SumAsync(queryable, selector, token);

        public override Task<TResult> MinAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => QueryableExtensions.MinAsync(queryable, selector, token);

        public override Task<TResult> MaxAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => QueryableExtensions.MaxAsync(queryable, selector, token);

        public override Task<double> AverageAsync<T, TMember>(IQueryable<T> queryable,
            Expression<Func<T, TMember>> selector, CancellationToken token)
            => QueryableExtensions.AverageAsync(queryable, selector, token);
    }
#pragma warning restore CS8714

    /// <summary>
    /// One <c>Where()</c>, through Marten's own marker methods, and no filtering of our own: the parser is the
    /// thing under test, including its refusal of an operator against a type that is not soft-deleted.
    /// </summary>
    public override async Task<IReadOnlyList<T>> QuerySoftDeletedAsync<T>(IDocumentReadOperations session,
        SoftDeleteFilter filter, CancellationToken token)
    {
        var query = ((IQuerySession)session).Query<T>();

        var filtered = filter.Operator switch
        {
            SoftDeleteOperator.MaybeDeleted => query.Where(x => x.MaybeDeleted()),
            SoftDeleteOperator.IsDeleted => query.Where(x => x.IsDeleted()),
            SoftDeleteOperator.DeletedSince => query.Where(x => x.DeletedSince(filter.At!.Value)),
            SoftDeleteOperator.DeletedBefore => query.Where(x => x.DeletedBefore(filter.At!.Value)),
            _ => throw new ArgumentOutOfRangeException(nameof(filter), filter.Operator, null)
        };

        return await filtered.ToListAsync(token);
    }

    public override void UndoDeleteWhere<T>(IDocumentSessionOperations session, Expression<Func<T, bool>> predicate)
        => ((IDocumentSession)session).UndoDeleteWhere(predicate);

    public override void HardDeleteWhere<T>(IDocumentSessionOperations session, Expression<Func<T, bool>> predicate)
        => ((IDocumentSession)session).HardDeleteWhere(predicate);

    /// <summary>
    /// Marten spells the cross-tenant escapes as element predicates INSIDE the <c>Where</c>, which the
    /// LINQ parser recognizes from the extension method's declaring type. That is why these are seam
    /// members rather than shared source: built anywhere else, the expression carries a
    /// <c>MethodInfo</c> the parser does not match, and it would fail at translation rather than
    /// compile time.
    /// </summary>
    public override async Task<IReadOnlyList<T>> QueryAllTenantsAsync<T>(
        IDocumentReadOperations session, CancellationToken token)
        => await ((IQuerySession)session).Query<T>().Where(x => x.AnyTenant()).ToListAsync(token);

    /// <inheritdoc cref="QueryAllTenantsAsync{T}" />
    public override async Task<IReadOnlyList<T>> QueryTenantsAsync<T>(
        IDocumentReadOperations session, string[] tenantIds, CancellationToken token)
        => await ((IQuerySession)session).Query<T>().Where(x => x.TenantIsOneOf(tenantIds)).ToListAsync(token);

    protected override async Task BuildStoreAsync(DocumentComplianceConfig config)
    {
        var options = new StoreOptions();
        // #6101: see ConnectionSource.ComplianceConnectionString
        options.Connection(ConnectionSource.ComplianceConnectionString);
        options.AutoCreateSchemaObjects = AutoCreate.All;
        options.DisableNpgsqlLogging = true;
        options.NameDataLength = 100;
        options.DatabaseSchemaName = (config.SchemaName ?? "doc_compliance").ToLowerInvariant();

        // The suites treat correlation id, causation id, last modified by and headers as captured only by a
        // type that asks for them (ITracked, or an explicit mapping). That is Marten's default again (#6144),
        // and this keeps it so whatever the default does next.
        options.Policies.ForAllDocuments(mapping =>
        {
            var metadata = mapping.Metadata;
            foreach (var column in new[] { metadata.CorrelationId, metadata.CausationId, metadata.LastModifiedBy, metadata.Headers })
            {
                if (column.Member == null) column.Enabled = false;
            }
        });

        // Marten creates document storage on demand, so DocumentTypes is not strictly required
        // here. Registering it anyway means ApplyAllConfiguredChangesToDatabaseAsync below actually
        // builds the tables up front, which keeps the first test of each suite off the lazy-DDL
        // path and makes CleanDocumentDataAsync a plain delete rather than a no-op against nothing.
        foreach (var documentType in config.DocumentTypes)
        {
            options.Storage.MappingFor(documentType);
        }

        // jasperfx#665/#666 (#5241). ValueTypes carries the strong-typed identifier wrappers the
        // suite's documents are keyed by, which LoadAsync<T>(object) needs resolved — the one member
        // of the document contract whose behavior depends on store configuration the contract itself
        // does not carry.
        //
        // Replayed for the same reason as DocumentTypes above, and with the same status: not
        // strictly required. Marten's identity convention already discovers a strong-typed id from
        // the document's Id property, which is how every value type these suites currently declare
        // reaches the store — the four suites pass with this loop deleted, so do not read it as
        // load-bearing. It is here because the fixture's job is to replay the config it was handed
        // rather than to rely on a convention reaching the same answer, and a value type that is
        // NOT a document's Id (a query parameter, a nested identity) would not be discovered.
        foreach (var valueType in config.ValueTypes)
        {
            options.RegisterValueType(valueType);
        }

        // jasperfx#819 (#5393). Load-bearing in the strongest sense, and NOT belt-and-braces like the
        // two loops above: GuidOptimisticConcurrencyCompliance's document implements IVersioned *and*
        // declares config.UseOptimisticConcurrency<T>(), because the stores disagree about whether the
        // marker is itself the opt-in or merely supplies the member to guard on. A fixture that drops
        // this does not make the suite skip -- on a store where the marker alone is not the opt-in,
        // every guard fact fails instead.
        //
        // Set on the mapping rather than through Schema.For<T>() because the config hands over a Type
        // and the fluent entry point is generic; Policies.ForAllDocuments(m => m.UseOptimisticConcurrency
        // = true) is the same move one level up.
        foreach (var type in config.OptimisticConcurrencyTypes)
        {
            options.Storage.MappingFor(type).UseOptimisticConcurrency = true;
        }

        // #5517. Replayed so DocumentConjoinedTenancyCompliance's per-tenant revision fact runs rather
        // than skipping -- it declares UseNumericRevisions<ComplianceLedgerEntry>() and is gated on
        // SupportsNumericRevisions below.
        //
        // Sets the same three fields the fluent UseNumericRevisions(true) sets, not just the flag: the
        // revision metadata column has to be enabled or nothing reads the value back, and the competing
        // Guid flavour has to be cleared because BOTH map to mt_version. That mutual exclusion is why
        // this loop runs AFTER the OptimisticConcurrencyTypes loop above and not before -- a type in
        // both lists is a contradiction, and last-writer-wins on the numeric side matches the fluent
        // API's own precedence rather than leaving the mapping with both flags set.
        foreach (var type in config.NumericRevisionTypes)
        {
            var mapping = options.Storage.MappingFor(type);
            mapping.UseNumericRevisions = true;
            mapping.UseOptimisticConcurrency = false;
            mapping.Metadata.Revision.Enabled = true;
            mapping.Metadata.Version.Enabled = false;
        }

        // #5517 / jasperfx#898. NOT optional, and not a skip if dropped: a single-tenanted store folds
        // both tenants' writes into one row, so DocumentConjoinedTenancyCompliance's isolation facts
        // FAIL rather than skip. MultiTenanted() is the conjoined opt-in per document type; the suite
        // names the types and the fixture replays them, exactly as with OptimisticConcurrencyTypes.
        foreach (var type in config.ConjoinedDocuments)
        {
            var mapping = options.Storage.MappingFor(type);
            mapping.TenancyStyle = TenancyStyle.Conjoined;

            // jasperfx#1562: the list-partitioned conjoined document axis, see MartenDocumentComplianceFixture.Jfx343.cs
            if (config.ListPartitionConjoinedDocuments)
            {
                partitionByTenantList(mapping, config);
            }
        }

        // #6367: what Metadata(m => m.Version.MapTo(x => x.Member)) / m.Revision.MapTo(...) set. The member's CLR type
        // names the mode: a Guid is the optimistic guard, an int or a long a numeric revision.
        foreach (var declaration in config.MappedVersionMembers)
        {
            var mapping = options.Storage.MappingFor(declaration.DocumentType);
            var member = (System.Reflection.MemberInfo?)declaration.DocumentType.GetProperty(declaration.MemberName)
                         ?? declaration.DocumentType.GetField(declaration.MemberName)
                         ?? throw new ArgumentOutOfRangeException(nameof(config),
                             $"{declaration.DocumentType.Name} has no member {declaration.MemberName}");
            var memberType = member is System.Reflection.PropertyInfo property
                ? property.PropertyType
                : ((System.Reflection.FieldInfo)member).FieldType;

            if (memberType == typeof(Guid))
            {
                mapping.UseOptimisticConcurrency = true;
                mapping.Metadata.Version.Enabled = true;
                mapping.Metadata.Version.Member = member;
            }
            else
            {
                mapping.UseNumericRevisions = true;
                mapping.UseOptimisticConcurrency = false;
                mapping.Metadata.Revision.Enabled = true;
                mapping.Metadata.Revision.Member = member;
                mapping.Metadata.Version.Enabled = false;
            }
        }

        // #5543 / jasperfx#870. What Schema.For<T>().SoftDeleted() sets, reached through the mapping because
        // the config hands over a Type and the fluent entry point is generic. NOT optional: a dropped replay
        // hard-deletes the rows, so "a soft-deleted row is excluded by default" passes vacuously while
        // "it comes back flagged when asked for" fails -- the worst of both.
        foreach (var type in config.SoftDeletedDocuments)
        {
            options.Storage.MappingFor(type).DeleteStyle = DeleteStyle.SoftDelete;
        }

        // #5543 / jasperfx#870. Schema.For<TRoot>().AddSubClass<TSub>() one level down. Registered on the
        // ROOT's mapping, which is what puts the sub-class in the root's table with an mt_doc_type
        // discriminator instead of a table of its own -- and a table of its own is exactly the shape that
        // makes "naming a sub-class returns only that sub-class" trivially true and therefore no test at all.
        foreach (var declaration in config.SubClasses)
        {
            options.Storage.MappingFor(declaration.Root).SubClasses.Add(declaration.SubClass);
        }

        // jasperfx#1488. Metadata(m => m.X.MapTo(x => x.Member)) for each column, reached through the mapping because the
        // config hands over a Type and a member name. MapTo turns the column on as well, which also overrides the
        // ForAllDocuments policy above that leaves unmapped tracking columns off.
        foreach (var declaration in config.MappedMetadataMembers)
        {
            var mapping = options.Storage.MappingFor(declaration.DocumentType);
            var member = (System.Reflection.MemberInfo?)declaration.DocumentType.GetProperty(declaration.MemberName)
                         ?? declaration.DocumentType.GetField(declaration.MemberName)
                         ?? throw new ArgumentOutOfRangeException(nameof(config),
                             $"{declaration.DocumentType.Name} has no member {declaration.MemberName}");

            var column = declaration.Column switch
            {
                ComplianceMetadataColumn.LastModified => mapping.Metadata.LastModified,
                ComplianceMetadataColumn.CreatedAt => mapping.Metadata.CreatedAt,
                ComplianceMetadataColumn.CorrelationId => mapping.Metadata.CorrelationId,
                ComplianceMetadataColumn.CausationId => mapping.Metadata.CausationId,
                ComplianceMetadataColumn.LastModifiedBy => mapping.Metadata.LastModifiedBy,
                ComplianceMetadataColumn.Headers => mapping.Metadata.Headers,
                _ => throw new ArgumentOutOfRangeException(nameof(config), $"Unknown metadata column {declaration.Column}")
            };

            column.Enabled = true;
            column.Member = member;
        }

        // jasperfx#1488. mt_created_at is opt-in on Marten (Metadata.CreatedAt.Enabled).
        foreach (var type in config.CreatedTimestampTypes)
        {
            options.Storage.MappingFor(type).Metadata.CreatedAt.Enabled = true;
        }

        // jasperfx#1319 (marten#6208). A computed index on one member, as Schema.For<T>().Index(x => x.Member) or
        // UniqueIndex(x => x.Member) declares it: DocumentIndexUsageCompliance looks for it in the report.
        foreach (var declaration in config.Indexes)
        {
            var mapping = options.Storage.MappingFor(declaration.DocumentType);
            var member = (System.Reflection.MemberInfo?)declaration.DocumentType.GetProperty(declaration.MemberName)
                         ?? declaration.DocumentType.GetField(declaration.MemberName)
                         ?? throw new ArgumentOutOfRangeException(nameof(config),
                             $"{declaration.DocumentType.Name} has no member {declaration.MemberName}");

            mapping.Indexes.Add(new ComputedIndex(mapping, [member]) { IsUnique = declaration.IsUnique });
        }

        // jasperfx#1488. Schema.For<T>().ForeignKey<TReferenced>(x => x.Member, fk => fk.OnDelete = ...) one level
        // down: the foreign key and the index on its column, as the fluent call adds them.
        foreach (var declaration in config.ForeignKeys)
        {
            var mapping = options.Storage.MappingFor(declaration.DocumentType);
            var foreignKey = mapping.AddForeignKey(declaration.MemberName, declaration.ReferencedType);
            if (declaration.CascadeDeletes)
            {
                foreignKey.OnDelete = Weasel.Postgresql.CascadeAction.Cascade;
            }

            mapping.AddIndex(foreignKey.ColumnNames[0]);
        }

        // jasperfx#1488. ForeignKey(x => x.Member, schema, table, column) one level down, against a table this
        // fixture creates in the store's schema before Marten builds its own.
        _externalKeyColumns.Clear();
        foreach (var declaration in config.ExternalForeignKeys)
        {
            await createExternalTableAsync(options.DatabaseSchemaName, declaration).ConfigureAwait(false);
            _externalKeyColumns[declaration.TableName] = declaration.ColumnName;

            var mapping = options.Storage.MappingFor(declaration.DocumentType);
            var duplicated = mapping.DuplicateField(declaration.MemberName);
            mapping.ForeignKeys.Add(new Weasel.Postgresql.Tables.ForeignKey(
                $"{mapping.TableName.Name}_{duplicated.ColumnName}_fkey")
            {
                LinkedTable = new Weasel.Postgresql.PostgresqlObjectName(options.DatabaseSchemaName, declaration.TableName),
                ColumnNames = [duplicated.ColumnName],
                LinkedNames = [declaration.ColumnName]
            });
        }

        // jasperfx#672 (#5249). The suite states the stream identity it needs and the fixture
        // replays it, rather than the fixture inferring it. This is load-bearing in the same way
        // ValueTypes above is not: DocumentSessionEventsCompliance and PendingStreamActionsCompliance
        // both append by string stream *key*, and Marten's default StreamIdentity is Guid — so a
        // fixture that drops this fails those suites on the append rather than on the thing they are
        // there to pin.
        //
        // It was previously inferred from EventTypes being non-empty, which happened to reach the
        // same answer only because every suite populating EventTypes wanted AsString. Nullable, so
        // null still means "leave the store on its own default" and the four document-only suites
        // sharing this schema are untouched.
        if (config.StreamIdentity.HasValue)
        {
            options.Events.StreamIdentity = config.StreamIdentity.Value;
        }

        // Registering event types does not by itself provoke event storage, so unlike the identity
        // switch above this needs no guard — for the document-only suites the list is empty.
        foreach (var eventType in config.EventTypes)
        {
            options.Events.AddEventType(eventType);
        }

        // jasperfx#679 (#5258). The one config member that is an INSTANCE rather than a Type,
        // because the suite has to hold the very listener it registered in order to read back what
        // the store handed it. Replayed through StoreOptions.AddCommitListener, which wraps each one
        // in Marten's internal DocumentCommitListenerAdapter and drops it on Options.Listeners.
        //
        // ⚠️ Load-bearing in the strongest sense of any line in this fixture: a fixture that drops
        // it does not make DocumentCommitListenerCompliance skip -- every fact in it fails, because
        // "the listener was never registered" and "the store never invokes listeners" are the same
        // observable result.
        foreach (var listener in config.CommitListeners)
        {
            options.AddCommitListener(listener);
        }

        // The seam for a consumer that needs a store this project cannot build. jasperfx#842's
        // search suite is the first: it reaches IDocumentReadOperations.Search, which core Marten
        // leaves as a hole (StoreOptions.SearchOperations) for Marten.PgVector's UsePgVector() to
        // fill -- and Marten.Testing cannot reference Marten.PgVector, because that is the
        // dependency arrow backwards.
        //
        // A hook rather than a second copy of this fixture, so the ten-odd replay loops above stay
        // stated once. Empty by default, so every existing suite is untouched.
        Configure(options, config);

        _store = new DocumentStore(options);

        await _store.Storage.ApplyAllConfiguredChangesToDatabaseAsync().ConfigureAwait(false);
    }

    private static async Task createExternalTableAsync(string schemaName, ExternalForeignKeyDeclaration declaration)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ComplianceConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"create schema if not exists {schemaName}; "
                          + $"create table if not exists {schemaName}.{declaration.TableName} ({declaration.ColumnName} integer primary key)";
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Wiping a store is administration rather than part of the document contract, so this is
    /// spelled on Marten's own Advanced surface — exactly the asymmetry the seam exists to absorb.
    /// </summary>
    public override Task CleanDocumentDataAsync() => _store.Advanced.Clean.DeleteAllDocumentsAsync();

    public override async ValueTask DisposeAsync()
    {
        if (_store != null)
        {
            await _store.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Last word on the options before the store is built, for a fixture in another test project
    /// that needs configuration this one cannot name.
    /// </summary>
    /// <remarks>
    /// See the call site: the reason it exists is that vector search ships in an optional package.
    /// A subclass overriding this gets every replay loop above for free and adds only what is its
    /// own.
    /// </remarks>
    protected virtual void Configure(StoreOptions options, DocumentComplianceConfig config)
    {
    }

}
