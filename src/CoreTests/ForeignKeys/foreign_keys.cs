using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace CoreTests.ForeignKeys;

public class foreign_keys: OneOffConfigurationsContext
{
    // jasperfx#1488: the insert, update, delete, cascade, ordering and id-as-key facts moved to the shared
    // DocumentForeignKeyCompliance (EventSourcingTests.Compliance.document_foreign_key_compliance). What stays is
    // configuration Marten alone spells: cycle detection and a key on a custom identity member.

    [Fact]
    public void throws_exception_on_cyclic_dependency()
    {
        // 9.0: cyclic-dependency detection now surfaces when the mappings
        // are first built (a lazy materialization step driven by AllKnownDocumentTypes
        // or the schema-migration pipeline) rather than at StoreOptions
        // configuration time (#4303). Force materialization by enumerating
        // every known document type on the assembled options.
        Should.Throw<InvalidOperationException>(() =>
        {
            var store = StoreOptions(_ =>
            {
                _.Schema.For<Node1>().ForeignKey<Node3>(x => x.Link);
                _.Schema.For<Node2>().ForeignKey<Node1>(x => x.Link);
                _.Schema.For<Node3>().ForeignKey<Node2>(x => x.Link);
            });
            ((IReadOnlyStoreOptions)store.Options).AllKnownDocumentTypes();
        }).Message.ShouldContain("Cyclic", Case.Insensitive);

    }

    [Fact]
    public async Task non_standard_id_can_be_a_foreign_key()
    {
        StoreOptions(_ =>
        {
            _.Schema.For<Node2>()
                .Identity(x => x.NonStandardId)
                .ForeignKey<Node1>(x => x.NonStandardId, fkc => fkc.DeleteAction = CascadeAction.Cascade);
        });

        var node1 = new Node1 { Id = Guid.NewGuid() };
        var node2 = new Node2 { NonStandardId = node1.Id };

        using (var session = theStore.LightweightSession())
        {
            session.Store(node1);
            session.Store(node2);
            await session.SaveChangesAsync();
        }

        using (var session = theStore.LightweightSession())
        {
            node1 = await session.LoadAsync<Node1>(node1.Id);
            node2 = await session.LoadAsync<Node2>(node2.NonStandardId);
            node1.ShouldNotBeNull();
            node2.ShouldNotBeNull();
            session.Delete(node1);
            await session.SaveChangesAsync();
        }

        using (var session = theStore.QuerySession())
        {
            (await session.LoadAsync<Node2>(node2.Id)).ShouldBeNull();
        }
    }

    public class Node1
    {
        public Guid Id { get; set; }
        public Guid Link { get; set; }
    }

    public class Node2
    {
        public Guid Id { get; set; }
        public Guid Link { get; set; }
        public Guid NonStandardId { get; set; }
    }

    public class Node3
    {
        public Guid Id { get; set; }
        public Guid Link { get; set; }
    }

}
