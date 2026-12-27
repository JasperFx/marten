using System.Threading.Tasks;
using JasperFx;
using Marten.Testing.Harness;
using Shouldly;
using ValueTypeTests.StrongTypedId;
using Xunit;

namespace ValueTypeTests.Bugs;

/// <summary>
/// #6436. A strong-typed id around an int or a long is assigned from the HiLo sequence, but
/// ValueTypeIdGeneration answered IsNumeric = false, so a store whose only numeric ids were strong-typed left
/// mt_hilo and mt_get_next_hi out of its schema, and the first Store() on AutoCreate.None failed with 42883.
/// </summary>
public partial class value_type_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "ValueTypeTests.Bugs.Bug_6436_hilo_for_strong_typed_numeric_ids.the_hilo_objects_are_part_of_the_schema_when_the_only_numeric_id_is_strong_typed")]
    public async Task the_hilo_objects_are_part_of_the_schema_when_the_only_numeric_id_is_strong_typed()
    {
        // The only document type has a strong-typed id around a long, assigned from the HiLo sequence
        StoreOptions(opts => opts.Schema.For<Issue2>());

        var script = theStore.Storage.Database.ToDatabaseScript();
        script.ShouldContain("mt_hilo");
        script.ShouldContain("mt_get_next_hi");

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // A second store on the same schema that creates nothing
        using var noCreate = SeparateStore(opts =>
        {
            opts.AutoCreateSchemaObjects = AutoCreate.None;
            opts.Schema.For<Issue2>();
        });

        await using var session = noCreate.LightweightSession();
        var issue = new Issue2 { Name = "strong" };
        session.Store(issue);
        await session.SaveChangesAsync();

        issue.Id.ShouldNotBeNull();
        issue.Id.Value.Value.ShouldBeGreaterThan(0);

        (await session.LoadAsync<Issue2>(issue.Id.Value)).ShouldNotBeNull();
    }
}
