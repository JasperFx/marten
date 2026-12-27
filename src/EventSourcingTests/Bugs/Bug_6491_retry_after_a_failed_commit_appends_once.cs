#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using EventSourcingTests.Dcb;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Bugs;

/// <summary>
///     #6491: a <c>SaveChangesAsync()</c> called again on the session of a failed one queued the event operations of
///     every pending stream a second time, next to the ones the failed save had queued and left behind. A plain append
///     was then stored twice, and a <c>StartStream</c> collided with itself, which hid the first failure.
/// </summary>
public class Bug_6491_retry_after_a_failed_commit_appends_once: OneOffConfigurationsContext
{
    private void configure(EventAppendMode appendMode)
    {
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = appendMode;
            opts.Events.AddEventType<StudentGraded>();
            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");

            // A plain Append or StartStream carries no inferred tags, so tag the event by rule
            opts.Events.TagWith<StudentGraded>(e => e.StudentId);
        });
    }

    // A trigger on mt_events that refuses every insert while bug_6491_refuse holds a row, with the 23514 of a check
    // constraint, which nothing retries
    private async Task armAsync()
    {
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand($"""
            create table if not exists {SchemaName}.bug_6491_refuse (n int);
            create or replace function {SchemaName}.bug_6491_refuse() returns trigger as $$
            begin
                if exists (select 1 from {SchemaName}.bug_6491_refuse) then
                    raise exception 'refused for #6491' using errcode = '23514';
                end if;
                return new;
            end
            $$ language plpgsql;
            drop trigger if exists bug_6491_refuse on {SchemaName}.mt_events;
            create trigger bug_6491_refuse before insert on {SchemaName}.mt_events
                for each row execute function {SchemaName}.bug_6491_refuse();
            insert into {SchemaName}.bug_6491_refuse values (1);
            """).ExecuteNonQueryAsync();
    }

    private async Task disarmAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand($"delete from {SchemaName}.bug_6491_refuse").ExecuteNonQueryAsync();
    }

    private async Task<long> countAsync(string table)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        return Convert.ToInt64(await conn.CreateCommand($"select count(*) from {SchemaName}.{table}")
            .ExecuteScalarAsync());
    }

    private static StudentGraded graded(StudentId student) => new(student, new CourseId(Guid.NewGuid()), 90);

    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task a_plain_append_retried_on_the_same_session_is_stored_once(EventAppendMode appendMode)
    {
        configure(appendMode);
        var student = new StudentId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using (var start = theStore.LightweightSession())
        {
            start.Events.StartStream(streamId, graded(student));
            await start.SaveChangesAsync();
        }

        await armAsync();

        await using var session = theStore.LightweightSession();
        session.Events.Append(streamId, graded(student));

        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());

        await disarmAsync();
        await session.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var events = await query.Events.FetchStreamAsync(streamId);
        events.Select(x => x.Version).ShouldBe([1L, 2L]);
        (await countAsync("mt_events where type <> 'tombstone'")).ShouldBe(2);

        // The tags of the retried event are written once too
        (await countAsync("mt_event_tag_student")).ShouldBe(2);
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(student))).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task a_started_stream_retried_on_the_same_session_is_stored_once(EventAppendMode appendMode)
    {
        configure(appendMode);
        var student = new StudentId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await armAsync();

        await using var session = theStore.LightweightSession();
        session.Events.StartStream(streamId, graded(student), graded(student));

        await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());

        // Used to throw ExistingStreamIdCollisionException: the stream collided with itself
        await disarmAsync();
        await session.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var events = await query.Events.FetchStreamAsync(streamId);
        events.Select(x => x.Version).ShouldBe([1L, 2L]);
        (await countAsync("mt_events where type <> 'tombstone'")).ShouldBe(2);
        (await countAsync("mt_event_tag_student")).ShouldBe(2);
    }

    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task a_lost_dcb_boundary_is_reported_again_on_a_retry(EventAppendMode appendMode)
    {
        configure(appendMode);
        var student = new StudentId(Guid.NewGuid());
        var query = new EventTagQuery().Or(student);

        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<StudentCourseEnrollment>(query);

        // Another session appends to the boundary before this one saves
        await using (var other = theStore.LightweightSession())
        {
            other.Events.StartStream(Guid.NewGuid(), graded(student));
            await other.SaveChangesAsync();
        }

        boundary.AppendOne(graded(student));
        await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());

        // The decision was taken on a boundary that moved, so a retry is refused the same way, and not as a stream id
        // colliding with itself
        await Should.ThrowAsync<DcbConcurrencyException>(() => session.SaveChangesAsync());

        await using var reader = theStore.QuerySession();
        (await reader.Events.QueryByTagsAsync(query)).Count.ShouldBe(1);
    }
}
