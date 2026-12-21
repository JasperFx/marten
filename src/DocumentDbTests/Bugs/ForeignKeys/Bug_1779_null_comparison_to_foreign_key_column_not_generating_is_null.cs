using System;
using System.Linq;
using System.Threading.Tasks;
using Bug1779;
using JasperFx;
using Marten;
using Marten.Testing.Harness;

using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace DocumentDbTests.Bugs
{
    public partial class foreign_key_regressions: OneOffConfigurationsContext
    {

        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_1779_null_comparison_to_foreign_key_column_not_generating_is_null.should_be_able_to_filter_with_null_value")]
        public async Task should_be_able_to_filter_with_null_value()
        {
            using var documentStore = SeparateStore(x =>
            {
                x.AutoCreateSchemaObjects = AutoCreate.All;
                x.Schema.For<HierarchyEntity>()
                    .ForeignKey<HierarchyEntity>(m => m.ParentId);
            });

            await documentStore.Advanced.Clean.DeleteAllDocumentsAsync();

            await using var session = documentStore.LightweightSession();
            session.Store(new HierarchyEntity {Name = "Test", ParentId = null});

            await session.SaveChangesAsync();

            await using var querySession = documentStore.QuerySession();

            var results = await querySession.Query<HierarchyEntity>()
                .Where(x => x.Name == "Test" && x.ParentId == null)
                .ToListAsync();

            results.Count.ShouldBe(1);
        }

        [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_1779_null_comparison_to_foreign_key_column_not_generating_is_null.should_be_able_to_filter_with_null_value_and_not_equals")]
        public async Task should_be_able_to_filter_with_null_value_and_not_equals()
        {
            using var documentStore = SeparateStore(x =>
            {
                x.AutoCreateSchemaObjects = AutoCreate.All;
                x.Schema.For<HierarchyEntity>()
                    .ForeignKey<HierarchyEntity>(m => m.ParentId);
            });

            await documentStore.Advanced.Clean.DeleteAllDocumentsAsync();

            var parentId = Guid.NewGuid();

            await using var session = documentStore.LightweightSession();
            session.Store(new HierarchyEntity {Id = parentId, Name = "Parent"}, new HierarchyEntity {Name = "Test", ParentId = parentId});

            await session.SaveChangesAsync();

            await using var querySession = documentStore.QuerySession();

            var results = await querySession.Query<HierarchyEntity>()
                .Where(x => x.Name == "Test" && x.ParentId != null)
                .ToListAsync();

            results.Count.ShouldBe(1);
        }
    }
}


namespace Bug1779
{
    public class HierarchyEntity
    {
        public Guid Id { get; set; }

        public string Name { get; set; }
        public Guid? ParentId { get; set; }
    }
}
