using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Bugs
{
    /// <summary>
    ///     #6456. A collection passed among the events of <c>Append</c> or <c>StartStream</c> binds to
    ///     <c>params object[]</c> and is stored as one event of type <c>List&lt;object&gt;</c>, with nothing thrown.
    /// </summary>
    public partial class event_type_regressions
    {
        [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6456_collection_passed_as_an_event.a_collection_among_the_events_is_refused",
            Skip = "Needs design: #6456")]
        public async Task a_collection_among_the_events_is_refused()
        {
            var id = Guid.NewGuid();
            await using var session = theStore.LightweightSession();

            var ex = await Record.ExceptionAsync(async () =>
            {
                session.Events.Append(id, new AEvent(), new List<object> { new BEvent() });
                await session.SaveChangesAsync();
            });

            ex.ShouldNotBeNull();
        }
    }
}
