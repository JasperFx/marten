using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using Marten.Events;
using Marten.Schema;

namespace Marten.Testing.Harness;

// jasperfx#1467 / jasperfx#1468: the fixture axes. Marten has both append modes, both DCB tag storages and
// tenant-partitioned events, so it declares all of them and runs the existing suites under each through the
// fixtures at the bottom of this file.
public partial class MartenComplianceFixture
{
    public override bool SupportsRichAppendMode => true;

    public override bool SupportsQuickAppendMode => true;

    public override bool SupportsHStoreTagStorage => true;

    /// <summary>
    ///     Not over <c>UseArchivedStreamPartitioning</c>, which Marten can't combine with it (marten#4596). See
    ///     <see cref="SupportsArchivedStreamPartitioning" /> for the other direction.
    /// </summary>
    public override bool SupportsTenantPartitionedEvents => !ArchivedStreamPartitioningAxis;

    /// <summary>
    ///     marten#6412 item 4: <c>Events.DcbConflictScope = DcbConflictScope.TagValue</c>, Marten 9's default and still
    ///     an option in Marten 10. <c>TagValueRecordingEventTypes</c> has no store-neutral twin: it detects conflicts
    ///     exactly as <c>TagValue</c> does and only writes extra version rows, so no fixture maps onto it.
    /// </summary>
    public override bool SupportsTagValueConflictScope => true;

    /// <summary>
    ///     marten#6412 item 5: <c>Events.UseArchivedStreamPartitioning</c>, the hot/cold split of <c>mt_events</c> and
    ///     <c>mt_streams</c> on <c>is_archived</c>. Not under the tenant-partitioned axis: Marten refuses
    ///     <c>UseTenantPartitionedEvents</c> together with <c>UseArchivedStreamPartitioning</c> at startup until
    ///     marten#4596 sub-partitions by both, so the partitioned facts skip there.
    /// </summary>
    public override bool SupportsArchivedStreamPartitioning => !TenantPartitionedAxis;

    /// <summary>
    ///     HStore keeps one value per tag type on <c>mt_events.tags</c>, and <c>EventTagOperations.BuildHstore</c>
    ///     refuses a second with a <c>MartenNotSupportedException</c>.
    /// </summary>
    public override bool SupportsSeveralValuesOfOneTagType => TagStorageAxis != ComplianceTagStorage.HStore;

    private static void applyAxisOptions(StoreOptions options, ComplianceStoreConfig config)
    {
        if (config.AppendMode.HasValue)
        {
            options.Events.AppendMode = config.AppendMode.Value;
        }

        if (config.TagStorage.HasValue)
        {
            options.Events.DcbStorageMode = config.TagStorage.Value == ComplianceTagStorage.HStore
                ? DcbStorageMode.HStore
                : DcbStorageMode.TagTables;
        }

        // marten#6412 item 4 (JasperFx 3.42): the store-neutral conflict scope onto Marten's own setting. Only set when
        // the axis asks, so every other suite keeps Marten 10's default, TagValueAndEventType
        if (config.DcbConflictScope is { } scope)
        {
            options.Events.DcbConflictScope = scope == ComplianceDcbConflictScope.TagValue
                ? DcbConflictScope.TagValue
                : DcbConflictScope.TagValueAndEventType;
        }

        // marten#6412 item 5 (JasperFx 3.42): only switched on, never off, so the other suites keep Marten's default
        if (config.UseArchivedStreamPartitioning)
        {
            options.Events.UseArchivedStreamPartitioning = true;
        }

        if (config.TenantPartitionedEvents)
        {
            options.Events.UseTenantPartitionedEvents = true;

            // Marten refuses the rich append mode under partitioning (StoreOptions.Validate), so a partitioned
            // store that did not pick a mode gets the quick one that keeps a caller's timestamps
            if (!config.AppendMode.HasValue)
            {
                options.Events.AppendMode = EventAppendMode.QuickWithServerTimestamps;
            }
        }
    }

    /// <summary>
    ///     <c>Advanced.AddMartenManagedTenantsAsync</c>, with each tenant id mapped onto a legal partition suffix:
    ///     the default tenant onto Marten's reserved <c>__default__</c>, and a hyphen onto an underscore.
    /// </summary>
    public override async Task RegisterTenantsAsync(IReadOnlyList<string> tenantIds)
    {
        var suffixes = tenantIds.Distinct().ToDictionary(x => x,
            x => x == StorageConstants.DefaultTenantId
                ? MartenManagedTenantListPartitions.DefaultTenantSuffix
                : x.Replace('-', '_'));

        await Store.Advanced.AddMartenManagedTenantsAsync(CancellationToken.None, suffixes).ConfigureAwait(false);
    }
}

/// <summary>jasperfx#1467: the existing suites under Marten's quick append mode.</summary>
public class MartenQuickAppendComplianceFixture: MartenComplianceFixture
{
    public override EventAppendMode? AppendModeAxis => EventAppendMode.Quick;
}

/// <summary>jasperfx#1467: the DCB suites with the tags inline on <c>mt_events</c>, in an hstore column.</summary>
public class MartenHStoreComplianceFixture: MartenComplianceFixture
{
    public override ComplianceTagStorage? TagStorageAxis => ComplianceTagStorage.HStore;
}

/// <summary>jasperfx#1467: both at once, which is what Marten's <c>hstore_dcb_quick_append_tests</c> covered.</summary>
public class MartenHStoreQuickAppendComplianceFixture: MartenComplianceFixture
{
    public override EventAppendMode? AppendModeAxis => EventAppendMode.Quick;

    public override ComplianceTagStorage? TagStorageAxis => ComplianceTagStorage.HStore;
}

/// <summary>jasperfx#1468: the existing suites over <c>UseTenantPartitionedEvents</c>.</summary>
public class MartenTenantPartitionedComplianceFixture: MartenComplianceFixture
{
    public override bool TenantPartitionedAxis => true;
}

/// <summary>
///     marten#6412 item 4: the DCB suites under <c>DcbConflictScope.TagValue</c>, with the tags in tag tables.
/// </summary>
public class MartenTagValueScopeComplianceFixture: MartenComplianceFixture
{
    public override ComplianceDcbConflictScope? DcbConflictScopeAxis => ComplianceDcbConflictScope.TagValue;
}

/// <summary>marten#6412 item 4: <c>DcbConflictScope.TagValue</c> with the tags inline on <c>mt_events</c>.</summary>
public class MartenHStoreTagValueScopeComplianceFixture: MartenTagValueScopeComplianceFixture
{
    public override ComplianceTagStorage? TagStorageAxis => ComplianceTagStorage.HStore;
}

/// <summary>marten#6412 item 5: the suites that archive, over <c>Events.UseArchivedStreamPartitioning</c>.</summary>
public class MartenArchivedPartitioningComplianceFixture: MartenComplianceFixture
{
    public override bool ArchivedStreamPartitioningAxis => true;
}

/// <summary>marten#6518: the archived partitions with the tags inline on <c>mt_events</c>.</summary>
public class MartenHStoreArchivedPartitioningComplianceFixture: MartenArchivedPartitioningComplianceFixture
{
    public override ComplianceTagStorage? TagStorageAxis => ComplianceTagStorage.HStore;
}
