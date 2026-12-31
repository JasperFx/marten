using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;

namespace DaemonTests.ProjectionDefinitions.Recorded;

// The projections whose definitions Marten 10.8.0-alpha.3 recorded in marten-10.8.0-alpha.3.projections.lock.json. It
// wrote the file from this source, so nothing in here may change. New cases go somewhere else.

public record RecOpened(string Region);
public record RecShipped(int Boxes);

public class RecTicket
{
    public Guid Id { get; set; }
    public int Boxes { get; set; }

    public static RecTicket Create(RecOpened e) => new();
    public void Apply(RecShipped e) => Boxes += e.Boxes;
}

// A document with code of its own and no handlers
public class RecParcel
{
    public Guid Id { get; set; }
    public int Boxes { get; set; }
    public bool Heavy => Boxes > 10;

    public static RecParcel Empty() => new();
}

// Options in the constructor, and side effects
public class RecParcelProjection: SingleStreamProjection<RecParcel, Guid>
{
    public RecParcelProjection()
    {
        Name = "Parcel";
        Options.BatchSize = 250;
        Options.CacheLimitPerTenant = 1000;
    }

    public RecParcel Create(RecOpened e) => RecParcel.Empty();
    public void Apply(RecShipped e, RecParcel parcel) => parcel.Boxes += e.Boxes;

    public override ValueTask RaiseSideEffects(IDocumentOperations operations, IEventSlice<RecParcel> slice) => new();
}

public class RecRate
{
    public int PerBox { get; set; } = 3;
}

public class RecCost
{
    public Guid Id { get; set; }
    public int Cost { get; set; }
}

public class RecCostProjection: SingleStreamProjection<RecCost, Guid>
{
    private readonly RecRate _rate;

    public RecCostProjection(RecRate rate)
    {
        _rate = rate;
        Name = "Cost";
    }

    public void Apply(RecShipped e, RecCost cost) => cost.Cost += e.Boxes * _rate.PerBox;
}

public static class RecordedProjections
{
    public static void Register(StoreOptions opts)
    {
        opts.Projections.Snapshot<RecTicket>(SnapshotLifecycle.Async);
        opts.Projections.CompositeProjectionFor("Tracking", composite =>
        {
            composite.Version = 2;
            composite.Add(new RecParcelProjection());
            composite.AddProjectionWithServices<RecCostProjection>(ServiceLifetime.Singleton, 2, x => x.Name = "Cost");
        });
    }
}
