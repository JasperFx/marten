using System.Threading.Tasks;
using Marten.Events.Schema;
using Npgsql;

namespace Marten.Testing.Harness;

/// <summary>
///     marten#6519 (jasperfx#1572): building a projection's tables a second time and switching to them.
/// </summary>
public partial class MartenComplianceFixture
{
    /// <summary>
    ///     With <c>Projections.EnableSwitchover</c>, which <c>ComplianceStoreConfig.ProjectionSwitchovers</c> turns on.
    /// </summary>
    public override bool SupportsProjectionSwitchovers => true;

    /// <summary>
    ///     Emptying a database keeps the generations, because a node that is still running may know one. No node of an
    ///     earlier fact is, and the facts count from 0.
    /// </summary>
    private async Task forgetGenerationsAsync()
    {
        if (!_store.Options.Projections.EnableSwitchover) return;

        await using var conn = _store.Storage.Database.CreateConnection();
        await conn.OpenAsync().ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"delete from {_store.Options.Events.DatabaseSchemaName}.{ProjectionGenerationsTable.Name}", conn);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
