using System;
using System.Linq;
using System.Threading.Tasks;
using DaemonTests.TeleHealth;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Composites;

/// <summary>
/// The projections of the documentation, which enrich what they are given. An appointment is cancelled in a page with
/// other events of it.
/// </summary>
public class an_appointment_cancelled_within_a_page: OneOffConfigurationsContext
{
    private readonly Guid _appointment = Guid.NewGuid();
    private readonly Patient _patient = new() { Id = Guid.NewGuid(), FirstName = "Ada", LastName = "Smith" };
    private readonly Provider _provider = new() { Id = Guid.NewGuid(), FirstName = "Grace", LastName = "Jones" };

    private async Task appendAsync(string events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(_appointment, events.Split(' ').Select(object (x) => x switch
        {
            "requested" => new AppointmentRequested(_patient.Id, "TX", "CARD"),
            "assigned" => new ProviderAssigned(_provider.Id),
            _ => new AppointmentCancelled()
        }).ToArray());
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("requested | assigned | cancelled")]
    [InlineData("requested assigned | cancelled")]
    [InlineData("requested cancelled")]
    [InlineData("requested assigned cancelled")]
    [InlineData("requested | assigned cancelled")]
    public async Task no_details_are_left_and_the_composite_goes_on(string pages)
    {
        StoreOptions(opts => opts.Projections.CompositeProjectionFor("TeleHealth", x =>
        {
            x.Add<AppointmentProjection>();
            x.Add<AppointmentDetailsProjection>(2);
        }));
        await using (var session = theStore.LightweightSession())
        {
            session.Store(_patient);
            session.Store(_provider);
            session.Store(new Specialty { Code = "CARD", Description = "Cardiology" });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        foreach (var page in pages.Split(" | "))
        {
            await appendAsync(page);
            await daemon.WaitForNonStaleData(10.Seconds());
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Appointment>(_appointment, TestContext.Current.CancellationToken)).ShouldBeNull();
        (await query.LoadAsync<AppointmentDetails>(_appointment, TestContext.Current.CancellationToken)).ShouldBeNull();
    }
}
