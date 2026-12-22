#nullable enable
using System;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using Marten.Testing.Harness;
using Xunit;

namespace TenantPartitionedEventsTests.Fixtures;

/// <summary>
/// One shared, Guid-keyed, tenant-partitioned <see cref="DocumentStore"/> for the classes that used to derive
/// from <see cref="PartitionedStoreContext"/> only to register types of their own (#6364). Those classes
/// built a new schema, and its partitioned event tables, for every test. Here the schema is built once per test
/// process, and each test isolates itself by tenant id instead, as the <see cref="GuidPartitionedFixture"/>
/// tests do.
/// </summary>
/// <remarks>
/// <para>
/// The registrations below are the union of what the moved classes configured, each local to the class named
/// beside it: event types, tag types and Inline projections over event types no other class appends. A class
/// that needs a store-wide flag, a daemon, a fresh schema or a first build stays on
/// <see cref="PartitionedStoreContext"/>.
/// </para>
/// <para>
/// The schema name carries the process id, so net9.0 and net10.0 runs against one database never collide.
/// </para>
/// </remarks>
public sealed class SharedPartitionedFixture: PartitionedFixtureBase
{
    public const int DaemonLockId = 19981024;
    public string SchemaName { get; } = $"tp_shared_p{Environment.ProcessId}";

    protected override void ConfigureStore(StoreOptions opts)
    {
        opts.Connection(ConnectionSource.ConnectionString);
        opts.DatabaseSchemaName = SchemaName;
        opts.Events.StreamIdentity = StreamIdentity.AsGuid;
        opts.Projections.DaemonLockId = DaemonLockId;
    }

    protected override void RegisterProjections(StoreOptions opts)
    {
        SharedPartitionedRegistrations.Apply(opts);
    }
}

[CollectionDefinition("shared-partitioned")]
public sealed class SharedPartitionedCollection: ICollectionFixture<SharedPartitionedFixture>;

/// <summary>
/// Base for a test class on the <see cref="SharedPartitionedFixture"/> store. <see cref="Store"/> and
/// <see cref="Schema"/> read as they did on <see cref="PartitionedStoreContext"/>, but the store is shared:
/// use a tenant of the test's own (<see cref="NewTenant"/>) for everything the test writes or counts.
/// </summary>
[Collection("shared-partitioned")]
public abstract class SharedPartitionedContext: IAsyncLifetime
{
    protected SharedPartitionedContext(SharedPartitionedFixture fixture)
    {
        Fixture = fixture;
    }

    protected SharedPartitionedFixture Fixture { get; }

    protected DocumentStore Store => Fixture.Store;

    protected string Schema => Fixture.SchemaName;

    /// <summary>
    /// A tenant id no other test uses. The prefix only makes failures easier to read.
    /// </summary>
    protected static string NewTenant(string prefix) => $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}";

    public virtual ValueTask InitializeAsync() => default;

    public virtual ValueTask DisposeAsync() => default;
}
