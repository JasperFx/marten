using Marten.Testing.Documents;
using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using JasperFx.Core;
using Marten.Schema.Identity;
using Marten.Testing.Harness;
using Xunit;
using Shouldly;

namespace DocumentDbTests.Bugs;

public partial class document_identity_shared_store_regressions: IntegrationContext
{
    public document_identity_shared_store_regressions(DefaultStoreFixture fixture): base(fixture)
    {
    }

    // The union of the folded classes' lists (#6365)
    protected override IEnumerable<Type> ClearedBeforeEachTest =>
    [
        typeof(IntDoc),
    ];

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_393_issue_with_identity_map.load_non_existing_with_a_store_should_return_new_added_document")]
    public async Task load_non_existing_with_a_store_should_return_new_added_document()
    {
        var routeId = CombGuidIdGeneration.NewGuid();

        using var session = theStore.IdentitySession();
        var details = await session.LoadAsync<RouteDetails>(routeId);
        details.ShouldBeNull();

        var routeDetails = new RouteDetails { Id = routeId };
        session.Store(routeDetails);

        details = await session.LoadAsync<RouteDetails>(routeId); // this was always null

        details.ShouldBeSameAs(routeDetails);
    }

}

public partial class document_identity_shared_store_regressions: IntegrationContext
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_393_issue_with_dirty_tracking_identity_map.load_non_existing_with_a_store_should_return_new_added_document")]
    public async Task load_non_existing_with_a_store_should_return_new_added_document_dirty_tracking()
    {
        var routeId = CombGuidIdGeneration.NewGuid();

        using var session = theStore.DirtyTrackedSession();
        var details = await session.LoadAsync<RouteDetails>(routeId);
        details.ShouldBeNull();

        var routeDetails = new RouteDetails { Id = routeId };
        session.Store(routeDetails);

        details = await session.LoadAsync<RouteDetails>(routeId);

        details.ShouldBeSameAs(routeDetails);
    }

}

public class RouteDetails
{
    public Guid Id { get; set; }
    public DateTime PlannedDate { get; set; }
    public DateTime PlannedSince { get; set; }
    public DateTime DrivingDate { get; set; }

    public string Status { get; set; }
}
