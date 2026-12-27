using System;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6448. A foreign key declared to a sub-class type resolved the referenced type with MappingFor, which built the
/// sub-class a document mapping of its own. The key then referenced an empty mt_doc_{subclass} table that no
/// document is ever stored in, and the schema gained that table. It now references the hierarchy's table.
/// </summary>
public partial class foreign_key_regressions
{
    [Theory(DisplayName = "DocumentDbTests.Bugs.Bug_6448_foreign_key_to_a_sub_class.key_to_a_sub_class_references_the_hierarchy_table")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task key_to_a_sub_class_references_the_hierarchy_table(bool hierarchyFirst)
    {
        StoreOptions(opts =>
        {
            if (hierarchyFirst)
            {
                opts.Schema.For<Bug6448Probe>().AddSubClass<Bug6448SubProbe>();
                opts.Schema.For<Bug6448Other>().ForeignKey<Bug6448SubProbe>(x => x.ProbeId);
            }
            else
            {
                opts.Schema.For<Bug6448Other>().ForeignKey<Bug6448SubProbe>(x => x.ProbeId);
                opts.Schema.For<Bug6448Probe>().AddSubClass<Bug6448SubProbe>();
            }
        });

        var sql = theStore.Storage.Database.ToDatabaseScript();
        sql.ShouldContain($"REFERENCES {SchemaName}.mt_doc_bug6448probe(id)");
        sql.ShouldNotContain("mt_doc_bug6448subprobe");

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var probe = new Bug6448SubProbe { Id = Guid.NewGuid() };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(probe);
            await session.SaveChangesAsync();
        }

        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Bug6448Other { Id = Guid.NewGuid(), ProbeId = probe.Id });
            await session.SaveChangesAsync();
        }
    }
}

public class Bug6448Probe
{
    public Guid Id { get; set; }
}

public class Bug6448SubProbe: Bug6448Probe
{
}

public class Bug6448Other
{
    public Guid Id { get; set; }
    public Guid ProbeId { get; set; }
}
