#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
///     #6490: <c>mt_quick_append_events</c> has one <c>varchar[]</c> parameter per tag type, in the order of
///     <c>Events.TagTypes</c>, and that order is not fixed between programs: tag types discovered from <c>[DcbTag]</c>
///     members follow <c>Type</c> hash codes. The quick append operations used to bind the tag arrays by position, so
///     a program whose order differed from the function's (another application on the same event store, or the next
///     version during a rolling deployment) wrote one tag type's values into another's table, with no error when the
///     values also cast. They now bind the tag arrays, and the arguments after them, by name.
///     Two stores register the same two tag types in opposite orders; the second never touches the schema.
/// </summary>
[Collection("OneOffs")]
public class Bug_6490_tag_arguments_are_bound_by_name: OneOffConfigurationsContext
{
    private static void configure(StoreOptions opts, EventAppendMode appendMode, bool courseFirst)
    {
        opts.Events.AppendMode = appendMode;
        opts.Events.DcbStorageMode = DcbStorageMode.TagTables;
        opts.Events.AddEventType<StudentEnrolled>();

        if (courseFirst)
        {
            opts.Events.RegisterTagType<CourseId>("course");
            opts.Events.RegisterTagType<StudentId>("student");
        }
        else
        {
            opts.Events.RegisterTagType<StudentId>("student");
            opts.Events.RegisterTagType<CourseId>("course");
        }
    }

    private async Task<List<Guid>> valuesIn(string tagTable)
    {
        await using var conn = theStore.Storage.Database.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select value from {SchemaName}.mt_event_tag_{tagTable}";

        var values = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(reader.GetGuid(0));
        return values;
    }

    [Theory]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task an_append_from_a_program_with_another_tag_type_order_files_each_tag_in_its_own_table(
        EventAppendMode appendMode)
    {
        // The first program creates the schema, so the function takes the course values first
        StoreOptions(opts => configure(opts, appendMode, courseFirst: true));
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // The second program has the other order and leaves the schema alone
        var other = SeparateStore(opts =>
        {
            configure(opts, appendMode, courseFirst: false);
            opts.AutoCreateSchemaObjects = AutoCreate.None;
        });

        theStore.Options.EventGraph.TagTypes.Select(x => x.TableSuffix).ShouldBe(["course", "student"]);
        other.Options.EventGraph.TagTypes.Select(x => x.TableSuffix).ShouldBe(["student", "course"]);

        var course = new CourseId(Guid.NewGuid());
        var student = new StudentId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        // Append twice, to a new stream and then to the same one: both go through mt_quick_append_events
        foreach (var name in new[] { "Alice", "Bob" })
        {
            await using var session = other.LightweightSession();
            var enrolled = session.Events.BuildEvent(new StudentEnrolled(name, "Math"));
            enrolled.WithTag(student, course);
            session.Events.Append(streamId, enrolled);
            await session.SaveChangesAsync();
        }

        (await valuesIn("course")).ShouldBe([course.Value, course.Value]);
        (await valuesIn("student")).ShouldBe([student.Value, student.Value]);

        await using var query = theStore.QuerySession();
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(course))).Count.ShouldBe(2);
        (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(student))).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task the_expected_version_still_reaches_the_function_after_the_named_tag_arguments(
        EventAppendMode appendMode)
    {
        StoreOptions(opts => configure(opts, appendMode, courseFirst: true));

        var course = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using (var session = theStore.LightweightSession())
        {
            var enrolled = session.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
            enrolled.WithTag(course);
            session.Events.Append(streamId, enrolled);
            await session.SaveChangesAsync();
        }

        // A wrong expected version is still refused, and a right one still commits, now that the tag arrays and
        // expected_version are named arguments
        await using (var session = theStore.LightweightSession())
        {
            var enrolled = session.Events.BuildEvent(new StudentEnrolled("Bob", "Math"));
            enrolled.WithTag(course);
            session.Events.Append(streamId, 5, enrolled);
            await Should.ThrowAsync<EventStreamUnexpectedMaxEventIdException>(() => session.SaveChangesAsync());
        }

        await using (var session = theStore.LightweightSession())
        {
            var enrolled = session.Events.BuildEvent(new StudentEnrolled("Carol", "Math"));
            enrolled.WithTag(course);
            session.Events.Append(streamId, 2, enrolled);
            await session.SaveChangesAsync();
        }

        await using var query = theStore.QuerySession();
        (await query.Events.FetchStreamAsync(streamId)).Count.ShouldBe(2);
    }
}
