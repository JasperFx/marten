using System.Threading.Tasks;

namespace Marten.Testing.Harness;

// jasperfx#1472: the flags and seams of the new event suites (EventTypeMappingCompliance and its neighbours).
public partial class MartenComplianceFixture
{
    /// <summary>
    ///     <c>Events.MapEventType(type, name)</c>, through <c>MartenComplianceRegistrar.MapEventType</c>.
    /// </summary>
    public override bool SupportsEventTypeAliases => true;

    /// <summary>
    ///     Rewrites the row's <c>type</c> and <c>mt_dotnet_type</c> to names nothing resolves, as
    ///     <c>Bug_1019_event_type_not_found_bad_exception_message</c> did.
    /// </summary>
    public override bool SupportsUnknownEventTypes => true;

    public override async Task MakeEventTypeUnknownAsync(long sequence)
    {
        await using var conn = Store.Storage.Database.CreateConnection();
        await conn.OpenAsync().ConfigureAwait(false);
        try
        {
            await using var command = conn.CreateCommand();
            command.CommandText =
                $"update {Store.Options.Events.DatabaseSchemaName}.mt_events set type = 'compliance_unknown_type', mt_dotnet_type = 'Compliance.Unknown, Compliance.Nowhere' where seq_id = :seq";
            command.Parameters.AddWithValue("seq", sequence);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     <c>IMartenDatabase.MarkEventsAsSkipped</c>, with <c>Events.EnableEventSkippingInProjectionsOrSubscriptions</c>
    ///     replayed from <c>ComplianceStoreConfig.EnableEventSkipping</c>.
    /// </summary>
    public override bool SupportsEventSkipping => true;

    public override Task MarkEventsAsSkippedAsync(long[] sequences)
        => Store.Storage.Database.MarkEventsAsSkipped(sequences);
}
