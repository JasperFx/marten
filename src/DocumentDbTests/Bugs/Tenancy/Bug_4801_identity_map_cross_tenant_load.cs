using System;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

// jasperfx#1502: the rest of this file moved to DocumentConjoinedTenancyCompliance's tenant-view facts. These two stay
// while the shared each_tenant_view_keeps_its_own_identity_map is a known Marten gap (see MartenComplianceKnownGaps).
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

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_4801_identity_map_cross_tenant_load.delete_via_for_tenant_ejects_only_that_tenants_cache")]
    public async Task delete_via_for_tenant_ejects_only_that_tenants_cache()
    {
        await configure();

        var id = Guid.NewGuid();

        await using (var seed = theStore.LightweightSession("A"))
        {
            seed.Store(new Doc { Id = id, Name = "tenant-A" });
            await seed.SaveChangesAsync();
        }

        await using (var seed = theStore.LightweightSession("B"))
        {
            seed.Store(new Doc { Id = id, Name = "tenant-B" });
            await seed.SaveChangesAsync();
        }

        await using var session = theStore.DirtyTrackedSession("A");

        (await session.ForTenant("A").LoadAsync<Doc>(id)).Name.ShouldBe("tenant-A");
        (await session.ForTenant("B").LoadAsync<Doc>(id)).Name.ShouldBe("tenant-B");

        // Delete ejects id from A's own identity map; B's cached instance must be untouched
        session.ForTenant("A").Delete<Doc>(id);

        (await session.ForTenant("B").LoadAsync<Doc>(id)).Name.ShouldBe("tenant-B");
    }

}
