using JasperFx.Events;

namespace Marten.Testing.Harness;

/// <summary>
/// jasperfx#1472: the capability flags and seams the extensions to the existing event suites added.
/// </summary>
public partial class MartenComplianceFixture
{
    /// <summary>
    /// <c>IDocumentSession.SetHeader</c>, which every event the session appends afterwards carries when
    /// <c>MetadataConfig.HeadersEnabled</c> is on.
    /// </summary>
    public override bool SupportsSessionHeaders => true;

    public override void SetSessionHeader(IDocumentOperations session, string key, object value)
        => ((IDocumentSession)session).SetHeader(key, value);

    /// <summary>
    /// A supplied <c>IEvent.Timestamp</c> is kept under Rich and QuickWithServerTimestamps appends. Quick takes
    /// every appended event's timestamp from the database, so the facts skip on a store built that way.
    /// </summary>
    public override bool SupportsEventTimestampOverrides => Store.Options.Events.AppendMode != EventAppendMode.Quick;

    /// <summary>
    /// <c>QueryRawEventsAsync</c> runs the predicate through <c>QueryAllRawEvents().Where()</c>.
    /// </summary>
    public override bool SupportsRawEventPredicates => true;
}
