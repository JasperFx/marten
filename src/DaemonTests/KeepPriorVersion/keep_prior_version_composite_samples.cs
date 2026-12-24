using System;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;

namespace DaemonTests.KeepPriorVersion;

public static class KeepPriorVersionCompositeSamples
{
    public static void Keep(StoreOptions opts)
    {
        #region sample_keep_prior_version_composite

        opts.Projections.CompositeProjectionFor("Orders", projection =>
        {
            projection.Version = 53;
            projection.Add(new OrderProjection("53"));
            projection.Add(new OrderDetailProjection("53"), 2);
            projection.Add(new CustomerTotalProjection("53"), 3);

            // Every member runs in both versions, until a later release removes this line
            projection.KeepPriorVersion(52);
        });

        #endregion
    }

    public static void KeepWhicheverIsServed(StoreOptions opts)
    {
        #region sample_keep_prior_version_composite_without_number

        opts.Projections.CompositeProjectionFor("Orders", projection =>
        {
            // Raise this whenever the documents of a member have to be built again
            projection.Version = 53;
            projection.Add(new OrderProjection("53"));
            projection.Add(new OrderDetailProjection("53"), 2);

            // Never changes
            projection.KeepPriorVersion();
        });

        #endregion
    }

    public static void DifferUpToAVersion(StoreOptions opts)
    {
        #region sample_keep_prior_version_composite_up_to_version

        opts.Projections.CompositeProjectionFor("Orders", projection =>
        {
            projection.Version = 54;
            projection.Add(new OrderProjection("54"));
            projection.Add(new OrderDetailProjection("54"), 2);
            projection.Add(new CustomerTotalProjection("54"), 3);
            projection.KeepPriorVersion();

            // Version 54 does not have this member any more
            projection.UpToVersion(53, prior => prior.Add(new OrderCountProjection("53")));

            // New in version 53
            projection.UpToVersion(52, prior => prior.Without<CustomerTotalProjection>());
        });

        #endregion
    }

    public static void Differ(StoreOptions opts)
    {
        #region sample_keep_prior_version_composite_members

        opts.Projections.CompositeProjectionFor("Orders", projection =>
        {
            projection.Version = 53;
            projection.Add(new OrderProjection("53"));
            projection.Add(new OrderDetailProjection("53"), 2);
            projection.Add(new CustomerTotalProjection("53"), 3);

            projection.KeepPriorVersion(52, prior =>
            {
                // New in version 53
                prior.Without<CustomerTotalProjection>();

                // The code of version 53 does not fit the documents of version 52
                prior.Replace<OrderDetailProjection>(new OrderDetailProjection("52"));

                // Version 53 does not have this member any more
                prior.Add(new OrderCountProjection("52"));
            });
        });

        #endregion
    }

    public static async Task Clean(IDocumentStore store, CancellationToken token)
    {
        #region sample_remove_a_retired_projection_version

        var cleanup = store.Advanced.ProjectionCleanup;

        // Changes nothing. Says what is there of version 52, and whether anything still needs it
        var plan = await cleanup.PlanAsync("Orders", 52, token: token);

        foreach (var database in plan.Databases)
        {
            foreach (var item in database.Remains.Items) Console.WriteLine($"{item.Kind} {item.Name}: {item.Size}");
        }

        if (plan.Objections.Count == 0)
        {
            await cleanup.ExecuteAsync(plan, token: token);
        }

        #endregion
    }
}
