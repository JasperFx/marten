namespace Marten.Testing.Harness;

// jasperfx#1472, the DCB half: the flags for the batched tag reads and the explicit tag type registration
public partial class MartenComplianceFixture
{
    /// <summary>
    /// jasperfx#1472. <c>IBatchedQuery.Events.QueryByTags</c> and <c>AggregateByTags&lt;T&gt;</c>, which
    /// <c>MartenComplianceBatch</c> forwards to.
    /// </summary>
    public override bool SupportsBatchedTagQueries => true;

    /// <summary>
    /// jasperfx#1472. <c>Events.RegisterTagType&lt;TTag, TInner&gt;(unwrapper, tableSuffix)</c>, which the registrar
    /// forwards to.
    /// </summary>
    public override bool SupportsExplicitTagTypeRegistration => true;

    /// <summary>
    /// marten#6412 item 6. <c>IBatchedQuery.Load&lt;T&gt;</c> in the same batch as the tag reads, which
    /// <c>MartenComplianceBatch.Load</c> forwards to.
    /// </summary>
    public override bool SupportsBatchedDocumentLoads => true;
}
