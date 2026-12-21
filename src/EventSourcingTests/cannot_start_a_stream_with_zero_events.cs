using System;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Events;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests;

public class cannot_start_a_stream_with_zero_events : IntegrationContext
{
    public cannot_start_a_stream_with_zero_events(DefaultStoreFixture fixture): base(fixture)
    {
    }

    public class IssueCreated
    {
        public Guid IssueId { get; set; }
        public string Description { get; set; }
    }

    public class IssueUpdated
    {
        public Guid IssueId { get; set; }
        public string Description { get; set; }
    }

    public class IssuesList { }


    [Fact]
    public async Task should_be_unable_to_start_a_stream_without_any_events_as_guid()
    {
        await UsePermutation(StorePermutation.GuidStreamIntEnum);

        var @event = new IssueCreated { IssueId = Guid.NewGuid(), Description = "Description" };

        var ex = Should.Throw<EmptyEventStreamException>(() =>
        {
            var streamId = theSession.Events.StartStream<IssuesList>(@event.IssueId);
        });

        ex.Message.ShouldContain("cannot be started without any events", Case.Insensitive);
    }

    [Fact]
    public async Task should_be_unable_to_start_a_stream_without_any_events_as_string()
    {
        await UsePermutation(StorePermutation.StringStreamIntEnum);

        var @event = new IssueCreated { IssueId = Guid.NewGuid(), Description = "Description" };

        var ex = Should.Throw<EmptyEventStreamException>(() =>
        {
            var streamId = theSession.Events.StartStream<IssuesList>(@event.IssueId.ToString());
        });

        ex.Message.ShouldContain("cannot be started without any events", Case.Insensitive);
    }

    [Fact]
    public async Task cannot_start_the_same_stream_twice_with_the_same_session()
    {
        await UsePermutation(StorePermutation.StringStreamIntEnum);

        var @event = new IssueCreated { IssueId = Guid.NewGuid(), Description = "Description" };

        theSession.Events.StartStream<IssuesList>(@event.IssueId.ToString(), @event);
        await theSession.SaveChangesAsync();

        var ex = await Should.ThrowAsync<ExistingStreamIdCollisionException>(async () =>
        {
            // Do it again
            theSession.Events.StartStream<IssuesList>(@event.IssueId.ToString(), @event);
            await theSession.SaveChangesAsync();
        });

    }
}
