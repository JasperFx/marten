#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ImTools;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Marten.Events.Daemon;
using Marten.Linq.Parsing;
using Microsoft.Extensions.Logging;
using NpgsqlTypes;
using Weasel.Core;
using Weasel.Postgresql;
using IReplayExecutor = JasperFx.Events.Daemon.IReplayExecutor;
using Table = Weasel.Postgresql.Tables.Table;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     Projection type that will write event data to a single database table
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2087",
    Justification = "Class-level: generic method/type argument flows reflective Type values into a DAM-annotated target. Source preserved at the registration boundary.")]
public partial class FlatTableProjection: ProjectionBase, IProjectionSource<IDocumentOperations, IQuerySession>,
    IProjectionSchemaSource, IInlineProjection<IDocumentOperations>, IJasperFxProjection<IDocumentOperations>
{
    private ImHashMap<Type, IEventHandler> _handlers = ImHashMap<Type, IEventHandler>.Empty;

    public FlatTableProjection(string tableName, SchemaNameSource schemaNameSource): this(
        new PostgresqlObjectName("public", tableName), schemaNameSource)
    {
    }

    public FlatTableProjection(DbObjectName tableName): this(tableName, SchemaNameSource.Explicit) { }

    private FlatTableProjection(DbObjectName tableName, SchemaNameSource schemaNameSource)
    {
        SchemaNameSource = schemaNameSource;
        Table = new Table(tableName);
    }

    SubscriptionType ISubscriptionSource.Type => SubscriptionType.FlatTableProjection;
    ShardName[] ISubscriptionSource.ShardNames() => [new ShardName(Name, ShardName.All, Version)];

    Type ISubscriptionSource.ImplementationType => GetType();

    SubscriptionDescriptor ISubscriptionSource.Describe(IEventStore store)
    {
        return new SubscriptionDescriptor(this, store);
    }

    public SchemaNameSource SchemaNameSource { get; }

    /// <summary>
    ///     The definition of the table being written to. You can use this to
    ///     modify the table structure or even add indexes
    /// </summary>
    public Table Table { get; }

    /// <summary>
    ///     Combine the events of a page, or of a unit of work, by the row they write, and write the rows that
    ///     change in the same way with one statement. Default is true. With false, every event is written by its
    ///     own statement, in the order the events happened. Set it in the projection's constructor.
    /// </summary>
    public bool UseBatchedWrites { get; set; } = true;

    /// <summary>
    ///     Rebuild the table from the stored events in SQL where the projection's mappings can be expressed that
    ///     way. Default is true. With false, a rebuild reads every event and applies it, as it always can.
    ///     Set it in the projection's constructor.
    /// </summary>
    public bool UseSqlRebuild { get; set; } = true;

    /// <summary>
    ///     How many numbers of the event sequence one range of the SQL rebuild covers. Each range is one
    ///     transaction, which also moves the projection's progress.
    /// </summary>
    internal int SqlRebuildRangeSize { get; set; } = 50000;

    /// <summary>
    ///     Null when the events of a page are combined by row. Otherwise the reason the events are written in the
    ///     order they happened in. Known once the projection is compiled.
    /// </summary>
    internal string? WhyNotBatched => _layout?.WhyNotBatched;

    /// <summary>
    ///     The reason the last rebuild that started as a SQL rebuild went through the events instead, or null
    /// </summary>
    internal string? LastSqlRebuildFallbackReason { get; set; }

    /// <summary>
    ///     Set when a range of the SQL rebuild failed. From then on, in this process, the projection is rebuilt
    ///     and caught up through the events, which can skip or dead letter an event that SQL could not read.
    /// </summary>
    internal string? SqlRebuildFailure { get; set; }

    /// <summary>
    ///     How many ranges of the event sequence the SQL rebuild has written for this projection
    /// </summary>
    internal int SqlRebuildRangesWritten;

    private FlatTableLayout? _layout;

    IEnumerable<ISchemaObject> IProjectionSchemaSource.CreateSchemaObjects(EventGraph events)
    {
        readSchema(events);

        // #6521: only the table. The mt_upsert_* functions of earlier versions are not created any more, and
        // the ones a database already has are left where they are.
        yield return Table;

        compileHandlers(events);
    }

    /// <summary>
    ///     The names of the <c>mt_upsert_*</c> functions this projection was written through before Marten 10.8
    /// </summary>
    internal IReadOnlyList<DbObjectName> LegacyUpsertFunctions(EventGraph events)
    {
        moveToSchema(events);

        return _handlers.Enumerate()
            .Select(x => x.Value.UpsertFunctionName(Table))
            .Where(x => x != null)
            .Distinct()
            .Select(x => (DbObjectName)new PostgresqlObjectName(Table.Identifier.Schema, x!))
            .ToList();
    }

    /// <summary>
    ///     Build the SQL rebuild of this projection, or say why its mappings cannot be expressed set-based (#6521)
    /// </summary>
    internal bool TryBuildSqlRebuild(DocumentStore store, ShardName shardName,
        [NotNullWhen(true)] out FlatTableSqlRebuild? rebuild, out string? reason)
    {
        EnsureCompiled(store.Options.EventGraph);

        if (SqlRebuildFailure != null)
        {
            rebuild = null;
            reason = SqlRebuildFailure;
            return false;
        }

        // In a fixed order, so that the statements read the same on every start
        var handlers = _handlers.Enumerate().Select(x => x.Value).OrderBy(x => x.EventType.FullName).ToList();

        return FlatTableSqlRebuild.TryBuild(this, _layout!, handlers, store, shardName, out rebuild, out reason);
    }

    private readonly System.Threading.Lock _compileLock = new();
    private volatile bool _compiled;

    /// <summary>
    ///     #6468: the handlers' SQL is compiled when the store is built, not only when something lists the schema
    ///     objects. Under <c>AutoCreate.None</c>, with the schema applied by a separate migration, nothing listed them
    ///     and every save failed.
    /// </summary>
    internal void EnsureCompiled(EventGraph events)
    {
        if (_compiled) return;

        lock (_compileLock)
        {
            if (_compiled) return;

            moveToSchema(events);

            // Nothing lists the schema objects of a member of a composite, and a rebuild has to empty its table too
            emptyTableOnTeardown();
            compileHandlers(events);
        }
    }

    private void compileHandlers(EventGraph events)
    {
        var layout = new FlatTableLayout(Table, UseBatchedWrites);

        foreach (var entry in _handlers.Enumerate())
        {
            entry.Value.Compile(events, Table);

            var mapped = new HashSet<int>();
            foreach (var op in entry.Value.Ops)
            {
                op.ColumnIndex = layout.IndexOf(op.ColumnName);

                // PostgreSQL refuses either when the event is written, as it always did
                if (op.ColumnIndex < 0 || !mapped.Add(op.ColumnIndex))
                {
                    layout.DoNotBatch(
                        $"{entry.Key.FullNameInCode()} maps the column {op.ColumnName} twice, or maps the primary key");
                }
            }

            layout.ReadConstraintUse(entry.Value);
        }

        _layout = layout;
        _compiled = true;
    }

    public Type ProjectionType => GetType();

    IReadOnlyList<AsyncShard<IDocumentOperations, IQuerySession>> ISubscriptionSource<IDocumentOperations, IQuerySession>.Shards()
    {
        return
        [
            new AsyncShard<IDocumentOperations, IQuerySession>(Options, ShardRole.Projection,
                new ShardName(Name, ShardName.All, Version), this, this)
        ];
    }

    private void apply(IDocumentOperations operations, IReadOnlyList<IEvent> events)
    {
        // #6468: a flat table inside another projection (a composite) is not one the store compiles when it is built
        if (!_compiled && operations.DocumentStore is DocumentStore store)
        {
            EnsureCompiled(store.Options.EventGraph);
        }

        // #6521: the events are combined by the row they write, and written with one statement for the rows that
        // change in the same way
        FlatTablePageWriter.Write(_layout!, _handlers, operations, events);
    }

    Task IJasperFxProjection<IDocumentOperations>.ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        apply(operations, events);
        return Task.CompletedTask;
    }

    ISubscriptionExecution ISubscriptionFactory<IDocumentOperations, IQuerySession>.BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store, IEventDatabase database, ILoggerFactory loggerFactory,
        ShardName shardName)
    {
        var logger = loggerFactory.CreateLogger(GetType());
        return new FlatTableProjectionExecution(shardName, this, store, database, logger);
    }

    ISubscriptionExecution ISubscriptionFactory<IDocumentOperations, IQuerySession>.BuildExecution(IEventStore<IDocumentOperations, IQuerySession> store, IEventDatabase database, ILogger logger,
        ShardName shardName)
    {
        return new FlatTableProjectionExecution(shardName, this, store, database, logger);
    }

    // #6521: a rebuild in SQL, where the mappings can be expressed set-based. The daemon asks the execution, which
    // answers the same.
    bool IProjectionSource<IDocumentOperations, IQuerySession>.TryBuildReplayExecutor(IEventStore<IDocumentOperations, IQuerySession> store, IEventDatabase database,
        out IReplayExecutor executor)
    {
        var execution = new FlatTableProjectionExecution(new ShardName(Name, ShardName.All, Version), this, store,
            database, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        if (execution.TryBuildReplayExecutor(out var replay))
        {
            // Nothing else holds this execution, so the replay disposes it when it is done
            ((FlatTableReplayExecutor)replay).OwnsExecution = true;
            executor = replay;
            return true;
        }

        _ = execution.DisposeAsync().AsTask();
        executor = default!;
        return false;
    }

    IInlineProjection<IDocumentOperations> IProjectionSource<IDocumentOperations, IQuerySession>.BuildForInline()
    {
        return this;
    }

    public Task ApplyAsync(IDocumentOperations operations, IEnumerable<StreamAction> streams, CancellationToken cancellation)
    {
        apply(operations, streams.SelectMany(x => x.Events).ToList());
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Write values for the designated event type to the table columns
    /// </summary>
    /// <param name="configure"></param>
    /// <param name="tablePrimaryKeySource">
    ///     If specified, tells the projection how to find the primary key value for the table
    ///     from the event data. If missing, the projection uses the event's stream identity by default
    /// </param>
    /// <typeparam name="T"></typeparam>
    public void Project<T>(Action<StatementMap<T>> configure, Expression<Func<T, object>>? tablePrimaryKeySource = null)
    {
        IncludeType<T>();

        assertReceivedEventType<T>();

        var members = tablePrimaryKeySource == null
            ? Array.Empty<MemberInfo>()
            : MemberFinder.Determine(tablePrimaryKeySource);

        var map = new StatementMap<T>(this, members, computedKeyFrom(tablePrimaryKeySource));

        configure(map);

        _handlers = _handlers.AddOrUpdate(typeof(T), map);
    }

    private static LambdaExpression? computedKeyFrom(LambdaExpression? tablePrimaryKeySource)
    {
        return tablePrimaryKeySource == null ? null : ComputedValue.From(tablePrimaryKeySource);
    }

    private static void assertReceivedEventType<T>()
    {
        if (typeof(T).Closes(typeof(IEvent<>)))
        {
            throw new ArgumentOutOfRangeException("T",
                "IEvent<T> cannot be used as the event type in this usage. Please use the actual event type");
        }

        if (!typeof(T).IsConcrete())
        {
            throw new ArgumentOutOfRangeException("T",
                "The event type in this usage must be a specific concrete event type");
        }
    }

    /// <summary>
    ///     Direct the projection to delete a row when this event type is encountered
    /// </summary>
    /// <param name="tablePrimaryKeySource">
    ///     If specified, tells the projection how to find the primary key value for the table
    ///     from the event data. If missing, the projection uses the event's stream identity by default
    /// </param>
    /// <typeparam name="T"></typeparam>
    public void Delete<T>(Expression<Func<T, object>>? tablePrimaryKeySource = null)
    {
        IncludeType<T>();
        assertReceivedEventType<T>();

        var members = tablePrimaryKeySource == null
            ? Array.Empty<MemberInfo>()
            : MemberFinder.Determine(tablePrimaryKeySource);

        _handlers = _handlers.AddOrUpdate(typeof(T), new EventDeleter<T>(members, Table, computedKeyFrom(tablePrimaryKeySource)));
    }

    private void readSchema(EventGraph events)
    {
        moveToSchema(events);
        emptyTableOnTeardown();
    }

    private void emptyTableOnTeardown()
    {
        var table = Table.Identifier.QualifiedName;
        if (Options.CleanUps.OfType<DeleteTableData>().Any(x => x.TableIdentifier == table)) return;

        Options.DeleteDataInTableOnTeardown(Table.Identifier);
    }

    private void moveToSchema(EventGraph events)
    {
        switch (SchemaNameSource)
        {
            case SchemaNameSource.DocumentSchema:
                Table.MoveToSchema(events.Options.DatabaseSchemaName);
                break;

            case SchemaNameSource.EventSchema:
                Table.MoveToSchema(events.DatabaseSchemaName);
                break;
        }
    }

    internal static IParameterSetter<IEvent> BuildPrimaryKeySetter<T>(MemberInfo[] members, StoreOptions storeOptions)
    {
        // It's off of IEvent directly
        if (members.Length == 1)
        {
            if (members[0].DeclaringType == typeof(IEvent))
            {
                return (IParameterSetter<IEvent>)BuildLeafParameterSetter(members[0], typeof(IEvent), storeOptions);
            }

            var setter = BuildLeafParameterSetter(members[0], typeof(T), storeOptions);
            return new EventForwarder<T>((IParameterSetter<T>)setter);
        }

        // IEvent<T>.Data.X: the member is read off the event data. #6466: anything else with two members is a
        // nested member of the event itself (x => x.Customer.Id), which the chain below follows
        if (members.Length == 2 && isEventDataMember(members[0]))
        {
            var inner = BuildLeafParameterSetter(members[1], typeof(T), storeOptions);
            return new EventForwarder<T>((IParameterSetter<T>)inner);
        }

        return BuildSetterForMembers<T>(members.Skip(0).ToArray(), storeOptions);
    }

    private static bool isEventDataMember(MemberInfo member)
    {
        return member.Name == nameof(IEvent.Data) && member.DeclaringType != null &&
               (member.DeclaringType == typeof(IEvent) || member.DeclaringType.Closes(typeof(IEvent<>)));
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal static IParameterSetter<IEvent> BuildSetterForMembers<T>(MemberInfo[] members, StoreOptions storeOptions)
    {
        if (members.Length == 1)
        {
            if (members[0].DeclaringType != typeof(IEvent))
            {
                var inner = BuildLeafParameterSetter(members[0], typeof(T), storeOptions);
                return new EventForwarder<T>((IParameterSetter<T>)inner);
            }
        }

        // off of something on the event - MemberFinder.Determine returns the chain
        // outer-to-leaf, e.g. [Foo, Bar, Value]. Reversing puts the leaf first so
        // the ParameterSetter at the bottom does the actual parameter write, and
        // each RelayParameterSetter wraps it with the next level out (handling
        // intermediate nulls).
        var leafFirst = members.Reverse().ToArray();

        // Leaf decides the storage db type and any value transform (enum->string,
        // value-type unwrap, etc.). Use that db type all the way up so intermediate
        // nulls write DBNull with the correct type.
        var (dbType, _) = ResolveLeafStorage(leafFirst[0].GetRawMemberType()!, storeOptions);

        var setter = BuildLeafParameterSetter(leafFirst[0], leafFirst[1].GetRawMemberType()!, storeOptions);

        for (var i = 1; i < leafFirst.Length; i++)
        {
            setter = typeof(RelayParameterSetter<,>).CloseAndBuildAs<object>(dbType, setter,
                leafFirst[i], leafFirst[i].DeclaringType!, leafFirst[i].GetRawMemberType()!);
        }

        return new EventForwarder<T>((IParameterSetter<T>)setter);
    }

    /// <summary>
    /// Build a leaf <see cref="ParameterSetter{TSource,TValue}"/> for a single
    /// member off of a known source type. Honors <see cref="StoreOptions"/> for
    /// enum storage, registered value types, and nullable variants of either —
    /// scenarios <see cref="PostgresqlProvider.ToParameterType(Type)"/> can't
    /// resolve on its own.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    private static object BuildLeafParameterSetter(MemberInfo member, Type sourceType, StoreOptions storeOptions)
    {
        var memberType = member.GetRawMemberType()!;
        var (dbType, transform) = ResolveLeafStorage(memberType, storeOptions);

        // Default path (no special handling): preserve historical 1-arg construction
        // so we don't churn the existing tests / reflection layout.
        if (transform == null)
        {
            return typeof(ParameterSetter<,>).CloseAndBuildAs<object>(member, sourceType, memberType);
        }

        // Special path (enum / value type / nullable variants): use the explicit
        // (member, dbType, transform) constructor so PostgresqlProvider never has
        // to infer a parameter type from the .NET wrapper type.
        return typeof(ParameterSetter<,>).CloseAndBuildAs<object>(
            member, dbType, transform,
            sourceType, memberType);
    }

    /// <summary>
    /// Decide the PostgreSQL parameter type and any value-projection function
    /// needed for a member of the supplied (possibly nullable) .NET type.
    /// </summary>
    /// <returns>
    /// <c>(dbType, transform)</c> where <c>transform</c> is non-null when the
    /// .NET value needs projection (enum-to-string, value-type-to-inner) before
    /// being handed to Npgsql.
    /// </returns>
    internal static (NpgsqlDbType dbType, Func<object, object?>? transform) ResolveLeafStorage(Type memberType, StoreOptions storeOptions)
    {
        // Unwrap Nullable<T> for the type-introspection pass. The runtime setter
        // sees the nullable type as TValue and writes DBNull whenever the value is null;
        // only the non-null value hits the transform.
        var nonNullable = Nullable.GetUnderlyingType(memberType) ?? memberType;

        if (nonNullable.IsEnum)
        {
            if (storeOptions.Advanced.DuplicatedFieldEnumStorage == EnumStorage.AsString)
            {
                return (NpgsqlDbType.Varchar, raw => raw.ToString());
            }

            // AsInteger: convert each enum value to its underlying int. Use
            // Convert.ToInt32 rather than a direct cast so non-Int32-backed enums
            // (byte, short, long) round-trip into the int column without a runtime cast error.
            return (NpgsqlDbType.Integer, raw => Convert.ToInt32(raw));
        }

        var valueTypeInfo = storeOptions.TryFindValueType(nonNullable);
        if (valueTypeInfo != null)
        {
            var innerDbType = PostgresqlProvider.Instance.ToParameterType(valueTypeInfo.SimpleType);
            var valueProperty = valueTypeInfo.ValueProperty;
            return (innerDbType, raw => valueProperty.GetValue(raw));
        }

        return (PostgresqlProvider.Instance.ToParameterType(memberType), null);
    }
}
