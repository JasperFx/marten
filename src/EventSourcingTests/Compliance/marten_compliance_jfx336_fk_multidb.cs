using System.Threading.Tasks;
using JasperFx.Events.ComplianceTests;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Compliance;

/*
 * JasperFx 3.36.0 (jasperfx#1488, parts 2 and 3): document foreign keys and database-per-tenant tenancy, ported from
 * tests Marten, Polecat and Fisher each kept by hand.
 */

/// <summary>
/// jasperfx#1488 part 2. Replaces CoreTests.ForeignKeys.foreign_keys apart from its cyclic-dependency and custom
/// identity facts, and DocumentDbTests' Bug_1429_fk_ordering_problems (foreign_key_regressions.try_to_persist).
/// </summary>
[Collection(DocumentComplianceCollection.Name)]
public class document_foreign_key_compliance: DocumentForeignKeyCompliance<MartenDocumentComplianceFixture>;

/// <summary>
/// jasperfx#1488 part 3. Replaces MultiTenancyTests' query_across_all_databases (the database-per-tenant class) and
/// the store-agnostic facts of find_database_for_tenant, read_your_writes_per_database and using_database_per_tenant.
/// The suite's three databases are dropped once the class has run.
/// </summary>
public class multi_database_tenancy_compliance
    : MultiDatabaseTenancyCompliance<MartenComplianceFixture, IDocumentOperations, IQuerySession>,
        IClassFixture<MultiDatabaseTenancyDatabases>;

/// <summary>
/// jasperfx#1562 (item 4): the same facts on a store that reads its tenant-to-database map out of a master table
/// (MultiTenantedDatabasesWithMasterDatabaseTable). Replaces MultiTenancyTests' read_your_writes_per_database. The
/// conjoined facts co-locate two tenants in one database, which the fixture builds as sharded tenancy either way.
/// </summary>
public class master_table_multi_database_tenancy_compliance
    : MultiDatabaseTenancyCompliance<MartenMasterTableTenancyComplianceFixture, IDocumentOperations, IQuerySession>,
        IClassFixture<MultiDatabaseTenancyDatabases>;

/// <summary>
/// Drops the databases <see cref="MultiDatabaseTenancyCompliance{TFixture,TOperations,TQuerySession}" /> asked the
/// fixture for, after every fact of the class has run. Each fact's fixture creates them only if they are missing.
/// </summary>
/// <remarks>
/// The names are fixed by the shared suite, and two classes here use them. A run with several worker processes can put
/// the two in different lanes, where the first to finish dropped the databases under the other (3D000, or 42P04 when
/// both created one). So a class holds a lock on the server while it runs, and the other waits for it.
/// </remarks>
public sealed class MultiDatabaseTenancyDatabases: IAsyncLifetime
{
    private const long LockId = 1488_1562;

    private NpgsqlConnection _lock;

    public async ValueTask InitializeAsync()
    {
        // Advisory locks belong to a database, and every lane has its own, so take this one where all lanes meet.
        // Not pooled, so that closing the connection releases the lock.
        _lock = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionSource.AdminConnectionString)
        {
            Database = "postgres", Pooling = false, CommandTimeout = 300
        }.ConnectionString);
        await _lock.OpenAsync();

        await using var command = new NpgsqlCommand($"select pg_advisory_lock({LockId})", _lock);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using var held = _lock;

        NpgsqlConnection.ClearAllPools();

        await using var conn = new NpgsqlConnection(ConnectionSource.AdminConnectionString);
        await conn.OpenAsync();
        foreach (var name in MultiDatabaseTenancyCompliance<MartenComplianceFixture, IDocumentOperations,
                     IQuerySession>.DatabaseNames)
        {
            var database = MartenComplianceFixture.DatabaseForThisWorker(name);
            await conn.KillIdleSessions(database);
            await conn.DropDatabase(database);
        }
    }
}
