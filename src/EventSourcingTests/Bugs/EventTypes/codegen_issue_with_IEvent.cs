using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Xunit;

namespace EventSourcingTests.Bugs;

public partial class event_type_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "EventSourcingTests.Bugs.CodeGenIEventIssue.TestAggregation")]
    public async Task TestAggregation()
    {
        var store = StoreOptions(_ =>
        {
            _.Projections.Add(new FooProjection(), ProjectionLifecycle.Inline);
        });

        using var session = store.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new FooCreated { Id = Guid.NewGuid() });
        await session.SaveChangesAsync();
    }

    [Fact(DisplayName = "EventSourcingTests.Bugs.CodeGenIEventIssue.TestRecordAggregation")]
    public async Task TestRecordAggregation()
    {
        var store = StoreOptions(_ =>
        {
            _.Projections.Add(new RecordProjection(), ProjectionLifecycle.Inline);
        });

        using var session = store.LightweightSession();
        var id = Guid.NewGuid();
        session.Events.Append(id, new RecordLogCreated(id));
        session.Events.Append(id, new RecordLogUpdated(id));

        await session.SaveChangesAsync();
    }
}

public class FooCreated
{
    public Guid Id { get; set; }
}

public class Foo
{
    public Guid Id { get; set; }
}

public class FooAuditLog
{
    public Guid Id { get; set; }
    public List<string> Changes { get; set; } = new List<string>();
}

public partial class FooProjection: MultiStreamProjection<FooAuditLog, Guid>
{
    public FooProjection()
    {
        Name = nameof(FooAuditLog);

        Identity<FooCreated>(x => x.Id);
    }

    public void Apply(IEvent<FooCreated> ev, FooAuditLog state) =>
        state.Changes.Add($"Foo was updated at {ev.Timestamp}");
}

public interface IRecordLogEvent
{
    Guid Id { get; init; }
}

public record RecordAuditLog(Guid Id, List<string> Changes);

public record RecordLogCreated(Guid Id): IRecordLogEvent;

public record RecordLogUpdated(Guid Id): IRecordLogEvent;

public partial class RecordProjection: MultiStreamProjection<RecordAuditLog, Guid>
{
    public RecordProjection()
    {
        Name = nameof(RecordAuditLog);

        Identity<IRecordLogEvent>(x => x.Id);
    }

    public RecordAuditLog Create(RecordLogCreated x) =>
        new RecordAuditLog(x.Id, new List<string>());

    public void Apply(IEvent<RecordLogUpdated> ev, RecordAuditLog state) =>
        state.Changes.Add($"Log was updated at {ev.Timestamp}");
}
