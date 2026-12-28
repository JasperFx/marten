using System.Collections.Generic;
using JasperFx.Events.ComplianceTests;

namespace Marten.Testing.Harness;

/// <summary>
///     jasperfx#1562: the flags and seams of the shared event store facts that came with JasperFx 3.43.
/// </summary>
public partial class MartenComplianceFixture
{
    /// <summary>
    ///     Item 4: Marten finds a tenant's database through its master tenant table with
    ///     <c>MultiTenantedDatabasesWithMasterDatabaseTable</c>.
    /// </summary>
    public override bool SupportsMasterTableTenancy => true;

    /// <summary>
    ///     Item 5: <c>LiveStreamAggregation&lt;T&gt;()</c> keeps a natural key lookup too, so a live aggregate resolves by
    ///     natural key with no snapshot stored. The registrar replays <c>LiveAggregation&lt;T&gt;()</c> as
    ///     <c>LiveStreamAggregation&lt;T&gt;()</c>.
    /// </summary>
    public override bool SupportsLiveNaturalKeys => true;

    /// <summary>
    ///     The tenant-to-database map read out of a master table in the compliance database, rather than declared
    ///     statically: the shape of <c>MultiTenancyTests.read_your_writes_per_database</c>. The master table gets a schema
    ///     of its own beside the store's, so each configuration seeds its own.
    /// </summary>
    private void configureMasterTableTenancy(StoreOptions options, ComplianceStoreConfig config,
        IReadOnlyDictionary<string, string> connectionStrings)
    {
        options.MultiTenantedDatabasesWithMasterDatabaseTable(x =>
        {
            x.ConnectionString = ConnectionSource.ComplianceConnectionString;
            x.SchemaName = (config.SchemaName ?? "compliance").ToLowerInvariant() + "_tenants";
            foreach (var (tenantId, databaseName) in _tenantDatabases)
            {
                x.RegisterDatabase(tenantId, connectionStrings[databaseName]);
            }
        });
    }
}

/// <summary>
///     jasperfx#1562: every multi-database store over this fixture finds its tenants' databases through a master table.
/// </summary>
public class MartenMasterTableTenancyComplianceFixture: MartenComplianceFixture
{
    public override bool MasterTableTenancyAxis => true;
}
