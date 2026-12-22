using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Services;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Xunit;
using Shouldly;

namespace DocumentDbTests.Bugs;

public partial class document_storage_regressions: OneOffConfigurationsContext
{
        // works
        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_2660_deletes_in_complex_order.Deleting_Single_DocType_In_One_Session_Works")]
        public async Task Deleting_Single_DocType_In_One_Session_Works()
        {
            // store & delete within same session
            await using var session = theStore.IdentitySession();
            var id = Guid.NewGuid();
            session.Store(new FooModel() { Id = id });
            session.Delete<FooModel>(id);
            await session.SaveChangesAsync();

            await using var session2 = theStore.IdentitySession();
            var model = await session.LoadAsync<FooModel>(id);
            model.ShouldBeNull();
        }

        // fails
        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_2660_deletes_in_complex_order.Deleting_Multiple_DocTypes_In_One_Session_Works")]
        public async Task Deleting_Multiple_DocTypes_In_One_Session_Works()
        {
            // store & delete within same session
            await using var session = theStore.IdentitySession();
            var id = Guid.NewGuid();
            session.Store(new FooModel() { Id = id });
            session.Store(new BarModel() { Id = id });
            session.Delete<FooModel>(id);
            session.Delete<BarModel>(id);

            session.PendingChanges.Operations().Count().ShouldBe(2);
            session.PendingChanges.Deletions().Count().ShouldBe(2);

            await session.SaveChangesAsync();

            await using var session2 = theStore.IdentitySession();
            var model = await session.LoadAsync<FooModel>(id);
            model.ShouldBeNull();
        }

        // also fails
        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_2660_deletes_in_complex_order.Delete_Where_Within_Same_Session_Doesnt_Affect_Actual_Delete")]
        public async Task Delete_Where_Within_Same_Session_Doesnt_Affect_Actual_Delete()
        {
            // store & delete in the same session
            using var session = theStore.IdentitySession();
            var id = Guid.NewGuid();
            session.Store(new FooModel() { Id = id });
            session.Store(new BarModel() { Id = Guid.NewGuid(), RelGuid = id });
            session.Delete<FooModel>(id);
            session.DeleteWhere<BarModel>(x => x.RelGuid == id);
            await session.SaveChangesAsync();

            await using var session2 = theStore.IdentitySession();
            var model = await session.LoadAsync<FooModel>(id);
            model.ShouldBeNull();
        }

        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_2660_deletes_in_complex_order.mixing_id_types_lightweight")]
        public async Task mixing_id_types_lightweight()
        {
            await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(IntDoc));
            await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(GuidDoc));

            await using var session1 = theStore.LightweightSession();

            const int id = 5;

            // store & delete guid doc
            var guid = Guid.NewGuid();

            session1.Store(new GuidDoc{Id = guid});
            session1.Delete<GuidDoc>(guid);

            // store & delete int doc
            session1.Store(new IntDoc(id));
            session1.Delete<IntDoc>(id);

            await session1.SaveChangesAsync();

            await using var session2 = theStore.QuerySession();
            (await session2.Query<IntDoc>().CountAsync()).ShouldBe(0);
            (await session2.Query<GuidDoc>().CountAsync()).ShouldBe(0);
        }

        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_2660_deletes_in_complex_order.mixing_id_types_identity")]
        public async Task mixing_id_types_identity()
        {
            await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(IntDoc));
            await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(GuidDoc));

            await using var session1 = theStore.IdentitySession();

            const int id = 5;

            // store & delete guid doc
            var guid = Guid.NewGuid();

            session1.Store(new GuidDoc{Id = guid});
            session1.Delete<GuidDoc>(guid);

            // store & delete int doc
            session1.Store(new IntDoc(id));
            session1.Delete<IntDoc>(id);

            await session1.SaveChangesAsync();

            await using var session2 = theStore.QuerySession();
            (await session2.Query<IntDoc>().CountAsync()).ShouldBe(0);
            (await session2.Query<GuidDoc>().CountAsync()).ShouldBe(0);
        }

        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_2660_deletes_in_complex_order.mixing_id_types_dirty_checking")]
        public async Task mixing_id_types_dirty_checking()
        {
            await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(IntDoc));
            await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(GuidDoc));

            await using var session1 = theStore.DirtyTrackedSession();

            const int id = 5;

            // store & delete guid doc
            var guid = Guid.NewGuid();

            session1.Store(new GuidDoc{Id = guid});
            session1.Delete<GuidDoc>(guid);

            // store & delete int doc
            session1.Store(new IntDoc(id));
            session1.Delete<IntDoc>(id);

            await session1.SaveChangesAsync();

            await using var session2 = theStore.QuerySession();
            (await session2.Query<IntDoc>().CountAsync()).ShouldBe(0);
            (await session2.Query<GuidDoc>().CountAsync()).ShouldBe(0);
        }

}

public class FooModel
{
    public Guid Id { get; set; }
}

public class BarModel
{
    public Guid Id { get; set; }
    public Guid RelGuid { get; set; }
}
