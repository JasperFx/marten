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

    public override bool SupportsTenantPartitionedEvents => true;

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

    private Task reRegisterPartitionedTenantsAsync()
        => Store.Options.Events.UseTenantPartitionedEvents
            ? RegisterTenantsAsync(ComplianceTenants.All)
            : Task.CompletedTask;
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
