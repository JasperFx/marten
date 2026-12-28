using System;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

// jasperfx#1502: the rest of this file moved to DocumentConjoinedTenancyCompliance's tenant-view facts, and
// delete_via_for_tenant_ejects_only_that_tenants_cache went with each_tenant_view_keeps_its_own_identity_map once JasperFx
// 3.41.0 made that fact pass here (marten#6412). The test below stays: it stores a NEW instance through a view whose map
// does not hold the id yet, which Marten accepts, and checks the other view kept its own. The shared facts only store
// again through a view that already holds the id, or take Marten's refusal of a second instance, so #4801's own shape
// (a Store through one tenant clobbering another tenant's entry) is exercised nowhere else.
public partial class document_tenancy_regressions: OneOffConfigurationsContext
{
    public class Doc
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
    }

    private async Task configure()
    {
        StoreOptions(opts =>
        {
            opts.Policies.AllDocumentsAreMultiTenanted();
        });
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_4801_identity_map_cross_tenant_load.store_across_tenants_does_not_overwrite_other_tenant_cache")]
    public async Task store_across_tenants_does_not_overwrite_other_tenant_cache()
    {
        await configure();

        var id = Guid.NewGuid();

        await using (var seed = theStore.LightweightSession("A"))
        {
            seed.Store(new Doc { Id = id, Name = "tenant-A" });
            await seed.SaveChangesAsync();
        }

        await using var session = theStore.DirtyTrackedSession("A");

        // Cache tenant A's instance in A's map
        var a = await session.ForTenant("A").LoadAsync<Doc>(id);
        a.Name.ShouldBe("tenant-A");

        // Storing a new instance for the same id under tenant B must not clobber A's cache
        session.ForTenant("B").Store(new Doc { Id = id, Name = "tenant-B" });

        var stillA = await session.ForTenant("A").LoadAsync<Doc>(id);
        stillA.Name.ShouldBe("tenant-A");
    }
}
