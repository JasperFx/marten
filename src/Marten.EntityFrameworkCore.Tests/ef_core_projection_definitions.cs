using System.Linq;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace Marten.EntityFrameworkCore.Tests;

/// <summary>
/// marten#6006 / jasperfx#1575: what the EF Core projections put into their projection definitions. Reading a
/// definition opens no database.
/// </summary>
public class ef_core_projection_definitions
{
    // The store has one projection
    private static ProjectionDefinition theDefinition(System.Action<StoreOptions> configure)
    {
        using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "efcore_definitions";
            configure(opts);
        });

        return ((IEventStore)store).ProjectionDefinitions().Single();
    }

    [Fact]
    public void an_event_projection_names_its_db_context_and_takes_every_event()
    {
        var definition =
            theDefinition(opts => opts.Projections.Add(new OrderSummaryProjection(), ProjectionLifecycle.Inline));

        definition.Name.ShouldBe(nameof(OrderSummaryProjection));

        // ProjectAsync is handed every event, so no handled event type can be read from a signature
        definition.Components[DefinitionKeys.Events].ShouldBe("all");
        definition.Components["efcore.dbContext"].ShouldBe(DefinitionTypeNames.For(typeof(TestDbContext)));

        // ProjectAsync is not a conventional handler, so the source generator does not hash the class, and the
        // definition says so instead of passing silently
        definition.Code.ShouldNotBe(ProjectionCodeVisibility.Visible);
        definition.CodeNotes.ShouldNotBeEmpty();
    }

    [Fact]
    public void an_aggregation_projection_is_described_by_its_base_class()
    {
        var definition = theDefinition(opts => opts.Add(new OrderAggregate(), ProjectionLifecycle.Inline));

        definition.Components[DefinitionKeys.Document].ShouldBe(DefinitionTypeNames.For(typeof(Order)));
        definition.Components.Keys.ShouldContain(x => x.StartsWith(DefinitionKeys.DocumentMember));
    }
}
