using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.Archiving;
using Marten.Events.Dcb;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DaemonTests.Aggregations;

public class LampCount
{
    public int Seen { get; set; }
    public void Apply(LampSeen _) => Seen++;
}

/// <summary>
/// marten#6555: a boundary reads a tag, and then an event with that tag arrives. The boundary's decision is out of date.
/// </summary>
public class a_raised_tag_and_a_boundary: OneOffConfigurationsContext
{
    public static readonly MatrixTheoryData<EventAppendMode, string> Writers = new(
        [EventAppendMode.Rich, EventAppendMode.Quick, EventAppendMode.QuickWithServerTimestamps],
        ["a session", "a projection in a new stream", "a projection in an older stream", "a projection in an archived stream"]);

    private string _tenant = StorageConstants.DefaultTenantId;

    [Theory]
    [MemberData(nameof(Writers))]
    public Task the_boundary_is_refused(EventAppendMode mode, string writer)
        => decideAsync(mode, writer, tag => new EventTagQuery().Or<LampTag>(tag));

    [Theory]
    [InlineData(DcbConflictScope.TagValue)]
    [InlineData(DcbConflictScope.TagValueRecordingEventTypes)]
    [InlineData(DcbConflictScope.TagValueAndEventType)]
    public Task the_boundary_reads_one_type_of_event(DcbConflictScope scope)
        => decideAsync(EventAppendMode.Quick, "a projection in a new stream",
            tag => new EventTagQuery().Or<LampSeen, LampTag>(tag), opts => opts.Events.DcbConflictScope = scope);

    [Theory]
    [InlineData("a projection in a new stream", false)]
    [InlineData("a projection in an older stream", false)]
    [InlineData("a projection in a new stream", true)]
    [InlineData("a projection in an older stream", true)]
    [InlineData("a projection in an archived stream", true)]
    public Task the_boundary_belongs_to_a_tenant(string writer, bool partitions)
    {
        _tenant = "djinn";
        return decideAsync(EventAppendMode.Quick, writer, tag => new EventTagQuery().Or<LampTag>(tag), opts =>
        {
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.UseTenantPartitionedEvents = partitions;
            opts.Policies.AllDocumentsAreMultiTenanted();
        });
    }

    private async Task decideAsync(EventAppendMode mode, string writer, Func<LampTag, EventTagQuery> read,
        Action<StoreOptions>? configure = null)
    {
        var token = TestContext.Current.CancellationToken;
        var tag = new LampTag(Guid.NewGuid().ToString());
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.AddEventType<LampSeen>();
            opts.Events.RegisterTagType<LampTag>("lamp");
            opts.Projections.Add(new LampProjection(slice =>
            {
                slice.AppendEvent(new LampSeen("raised"));
                slice.RaisedEvents().Last().WithTag(tag);
            }), ProjectionLifecycle.Async);
            configure?.Invoke(opts);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        if (theStore.Options.Events.UseTenantPartitionedEvents)
        {
            await theStore.Advanced.AddMartenManagedTenantsAsync(token, _tenant);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        // The tag has a version before the boundary reads it
        await appendAsync(Guid.NewGuid(), new LampSeen("first"), tag);
        var older = Guid.NewGuid();
        await appendAsync(older, new LampDusted());
        await daemon.WaitForNonStaleData(20.Seconds());

        await using var deciding = theStore.LightweightSession(_tenant);
        var boundary = await deciding.Events.FetchForWritingByTags<LampCount>(read(tag), token);
        boundary.Aggregate.ShouldNotBeNull().Seen.ShouldBe(1);

        switch (writer)
        {
            case "a session":
                await appendAsync(Guid.NewGuid(), new LampSeen("raised"), tag);
                break;
            case "a projection in a new stream":
                await appendAsync(Guid.NewGuid(), new LampLit("Aladdin"));
                break;
            case "a projection in an older stream":
                await appendAsync(older, new LampLit("Aladdin"));
                break;
            case "a projection in an archived stream":
                await using (var session = theStore.LightweightSession(_tenant))
                {
                    session.Events.Append(older, new LampLit("Aladdin"), new Archived("done"));
                    await session.SaveChangesAsync(token);
                }

                break;
        }

        await daemon.WaitForNonStaleData(20.Seconds());
        await using (var query = theStore.LightweightSession(_tenant))
        {
            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or<LampTag>(tag), token)).Count.ShouldBe(2);
        }

        var decided = deciding.Events.BuildEvent(new LampSeen("decided"));
        decided.WithTag(tag);
        boundary.AppendOne(decided);
        await Should.ThrowAsync<DcbConcurrencyException>(() => deciding.SaveChangesAsync(token));
    }

    /// <summary>
    /// A page and a session lock the rows of the same tags. Both take them in one order, whatever the order of the tags.
    /// </summary>
    [Theory]
    [InlineData(EventAppendMode.Rich)]
    [InlineData(EventAppendMode.Quick)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps)]
    public async Task a_page_raises_the_tags_that_sessions_append(EventAppendMode mode)
    {
        var tags = Enumerable.Range(0, 8).Select(_ => new LampTag(Guid.NewGuid().ToString())).ToArray();
        StoreOptions(opts =>
        {
            opts.Events.AppendMode = mode;
            opts.Events.AddEventType<LampSeen>();
            opts.Events.RegisterTagType<LampTag>("lamp");
            opts.Projections.Add(new LampProjection(slice =>
            {
                foreach (var tag in tags.Reverse())
                {
                    slice.AppendEvent(new LampSeen("raised"));
                    slice.RaisedEvents().Last().WithTag(tag);
                }
            }), ProjectionLifecycle.Async);
        });
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();

        await Parallel.ForEachAsync(Enumerable.Range(0, 100), new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (i, token) =>
            {
                await appendAsync(Guid.NewGuid(), new LampLit("Aladdin"));
                await appendAsync(Guid.NewGuid(), new LampSeen("appended"), i % 2 == 0 ? tags : [.. tags.Reverse()]);
            });

        await daemon.WaitForNonStaleData(30.Seconds());
        await using var query = theStore.LightweightSession();
        foreach (var tag in tags)
        {
            var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or<LampTag>(tag),
                TestContext.Current.CancellationToken);
            events.Select(x => ((LampSeen)x.Data).Name).CountBy(x => x).OrderBy(x => x.Key)
                .ShouldBe([new("appended", 100), new("raised", 100)]);
        }
    }

    private async Task appendAsync(Guid lamp, object data, params LampTag[] tags)
    {
        await using var session = theStore.LightweightSession(_tenant);
        var e = session.Events.BuildEvent(data);
        if (tags.Length > 0) e.WithTag([.. tags]);
        session.Events.Append(lamp, e);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
