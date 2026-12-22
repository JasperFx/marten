using System;
using System.Threading;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.Projections;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using MyAggregate = DaemonTests.MultiTenancy.MyAggregate;
using UserCreated = DaemonTests.Aggregations.UserCreated;

namespace DaemonTests.Bugs;

public partial class async_projection_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "DaemonTests.Bugs.Bug_2159_using_QuerySession_within_async_aggregation.use_query_session_within_async_aggregation")]
    public async Task use_query_session_within_async_aggregation()
    {
        StoreOptions(opts => opts.Projections.Add(new UserAggregate(), ProjectionLifecycle.Async));

        var streamId = Guid.NewGuid();
        var user = new User { UserName = "Blue"};

        theSession.Store(user);
        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);

        theSession.Events.StartStream(streamId, new UserCreated());
        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);


        theSession.Events.Append(streamId, new UserUpdated{UserId = user.Id});
        await theSession.SaveChangesAsync(TestContext.Current.CancellationToken);

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<UserAggregate>(CancellationToken.None);

        var aggregate = await theSession.LoadAsync<MyAggregate>(streamId, TestContext.Current.CancellationToken);
        aggregate.UpdatedBy.ShouldBe("Blue");

    }
}

public partial class UserAggregate: SingleStreamProjection<MyAggregate, Guid>
{
    public UserAggregate()
    {
        DeleteEvent<UserDeleted>();
    }


    public async Task Apply(UserUpdated @event, MyAggregate aggregate, IQuerySession session)
    {
        var user = await session.LoadAsync<User>(@event.UserId);
        aggregate.UpdatedBy = user.UserName;
    }

    public MyAggregate Create(UserCreated @event)
    {
        return new MyAggregate { };
    }


}
