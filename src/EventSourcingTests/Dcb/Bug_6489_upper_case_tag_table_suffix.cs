#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public record Bug6489CourseId(Guid Value);

public record Bug6489SeatTaken(string Student);

public class Bug6489Seats
{
    public Guid Id { get; set; }
    public int Taken { get; set; }

    public void Apply(Bug6489SeatTaken _) => Taken++;
}

/// <summary>
///     #6489: a tag table suffix with an upper-case letter. The table is created as <c>"mt_event_tag_Course"</c>,
///     because the schema object quotes its name, and every statement that names the table has to quote it the same
///     way: written bare, PostgreSQL folds it to lower case and finds no such relation (42P01).
/// </summary>
[Collection("OneOffs")]
public class Bug_6489_upper_case_tag_table_suffix: OneOffConfigurationsContext
{
    private void configure(EventAppendMode appendMode, bool conjoined, bool archivedPartitioning = false)
    {
        StoreOptions(opts =>
        {
            if (conjoined) opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.AppendMode = appendMode;
            opts.Events.UseArchivedStreamPartitioning = archivedPartitioning;

            opts.Events.AddEventType<Bug6489SeatTaken>();
            opts.Events.RegisterTagType<Bug6489CourseId>("Course").ForAggregate<Bug6489Seats>();
            opts.Projections.LiveStreamAggregation<Bug6489Seats>();
        });
    }

    [Theory]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, false, false)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, true, false)]
    [InlineData(EventAppendMode.Quick, false, false)]
    [InlineData(EventAppendMode.Quick, true, true)]
    [InlineData(EventAppendMode.Rich, false, false)]
    [InlineData(EventAppendMode.Rich, true, true)]
    public async Task tagged_appends_and_tag_reads_work(EventAppendMode appendMode, bool conjoined,
        bool archivedPartitioning)
    {
        configure(appendMode, conjoined, archivedPartitioning);

        var course = new Bug6489CourseId(Guid.NewGuid());
        var other = new Bug6489CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        // A StartStream, an append to an existing stream, and an event with two tags of the type
        var streamId = Guid.NewGuid();
        theSession.Events.StartStream(streamId, theSession.Events.BuildEvent(new Bug6489SeatTaken("Alice")).WithTag(course));
        await theSession.SaveChangesAsync();

        theSession.Events.Append(streamId,
            theSession.Events.BuildEvent(new Bug6489SeatTaken("Bob")).WithTag(course, other));
        await theSession.SaveChangesAsync();

        // Through a boundary
        await using (var session = theStore.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<Bug6489Seats>(query);
            boundary.Aggregate!.Taken.ShouldBe(2);
            boundary.AppendOne(session.Events.BuildEvent(new Bug6489SeatTaken("Carol")).WithTag(course));
            await session.SaveChangesAsync();
        }

        await using var querySession = theStore.QuerySession();
        (await querySession.Events.QueryByTagsAsync(query)).Count.ShouldBe(3);
        (await querySession.Events.QueryByTagsAsync(new EventTagQuery().Or(other))).Count.ShouldBe(1);
        (await querySession.Events.EventsExistAsync(query)).ShouldBeTrue();
        (await querySession.Events.AggregateByTagsAsync<Bug6489Seats>(query))!.Taken.ShouldBe(3);

        (await querySession.Events.QueryAllRawEvents().Where(x => x.HasTag(other)).ToListAsync()).Count.ShouldBe(1);

        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task archiving_and_deleting_a_stream_work()
    {
        configure(EventAppendMode.QuickWithServerTimestamps, conjoined: false, archivedPartitioning: true);

        var course = new Bug6489CourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        var archived = theSession.Events.StartStream(theSession.Events.BuildEvent(new Bug6489SeatTaken("Alice")).WithTag(course)).Id;
        var deleted = theSession.Events.StartStream(theSession.Events.BuildEvent(new Bug6489SeatTaken("Bob")).WithTag(course)).Id;
        await theSession.SaveChangesAsync();

        theSession.Events.ArchiveStream(archived);
        await theSession.SaveChangesAsync();

        await using (var query1 = theStore.QuerySession())
        {
            (await query1.Events.QueryByTagsAsync(query)).Count.ShouldBe(1);
        }

        theSession.Events.TombstoneStream(deleted);
        await theSession.SaveChangesAsync();

        await using var query2 = theStore.QuerySession();
        (await query2.Events.EventsExistAsync(query)).ShouldBeFalse();
    }
}
