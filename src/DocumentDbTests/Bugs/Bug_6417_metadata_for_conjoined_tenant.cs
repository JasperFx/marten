using System;
using System.Threading.Tasks;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

// #6417 — MetadataForAsync() selected by id alone. On a conjoined table two tenants can
// hold the same id, so the query could return the other tenant's version, tenant id, and
// deleted flag. Each session must see only its own tenant's row.
public class Bug_6417_metadata_for_conjoined_tenant: BugIntegrationContext
{
    public class TenantedDoc
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
    }

    [Fact]
    public async Task metadata_for_async_returns_the_sessions_own_tenant_row()
    {
        StoreOptions(opts => opts.Schema.For<TenantedDoc>().MultiTenanted());

        var id = Guid.NewGuid();
        var docA = new TenantedDoc { Id = id, Name = "from-a" };
        var docB = new TenantedDoc { Id = id, Name = "from-b" };

        await using (var sessionA = theStore.LightweightSession("a"))
        {
            sessionA.Store(docA);
            await sessionA.SaveChangesAsync();
        }

        await using (var sessionB = theStore.LightweightSession("b"))
        {
            sessionB.Store(docB);
            await sessionB.SaveChangesAsync();
        }

        // Distinct versions: update tenant b so the two rows cannot share mt_version.
        await using (var sessionB = theStore.LightweightSession("b"))
        {
            docB.Name = "from-b-updated";
            sessionB.Store(docB);
            await sessionB.SaveChangesAsync();
        }

        Guid versionA;
        Guid versionB;

        await using (var queryA = theStore.QuerySession("a"))
        {
            var metadataA = await queryA.MetadataForAsync(docA);
            metadataA.ShouldNotBeNull();
            metadataA.TenantId.ShouldBe("a");
            metadataA.CurrentVersion.ShouldNotBe(Guid.Empty);
            versionA = metadataA.CurrentVersion;
        }

        await using (var queryB = theStore.QuerySession("b"))
        {
            var metadataB = await queryB.MetadataForAsync(docB);
            metadataB.ShouldNotBeNull();
            metadataB.TenantId.ShouldBe("b");
            metadataB.CurrentVersion.ShouldNotBe(Guid.Empty);
            versionB = metadataB.CurrentVersion;
        }

        versionA.ShouldNotBe(versionB);
    }
}
