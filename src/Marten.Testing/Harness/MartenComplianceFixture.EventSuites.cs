using System.Threading.Tasks;

namespace Marten.Testing.Harness;

// jasperfx#1472: the flags and seams of the new event suites (EventTypeMappingCompliance and its neighbours).
public partial class MartenComplianceFixture
{
    /// <summary>
    ///     <c>Events.MapEventType(type, name)</c>, through <c>MartenComplianceRegistrar.MapEventType</c>.
    /// </summary>
    public override bool SupportsEventTypeAliases => true;

    // SupportsUnknownEventTypes / MakeEventTypeUnknownAsync (jasperfx#1469) live in MartenComplianceFixture.cs.

    /// <summary>
    ///     <c>IMartenDatabase.MarkEventsAsSkipped</c>, with <c>Events.EnableEventSkippingInProjectionsOrSubscriptions</c>
    ///     replayed from <c>ComplianceStoreConfig.EnableEventSkipping</c>.
    /// </summary>
    public override bool SupportsEventSkipping => true;

    public override Task MarkEventsAsSkippedAsync(long[] sequences)
        => Store.Storage.Database.MarkEventsAsSkipped(sequences);
}
