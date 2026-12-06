using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Events.TenantPartitioning;
using Marten.Storage;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace TenantPartitionedEventsTests.Migration;

public record Bug6234StudentId(Guid Value);

public record Bug6234Noted(string Text);

/// <summary>
/// #6234: <see cref="ConjoinedToPartitionedMigration" /> read its source through <c>QueryAllRawEvents</c>, which does
/// not read stored tags, so a tag an event only got from an explicit <c>WithTag(...)</c> never reached the target.
/// After the migration the partitioned store's tag queries missed those events, with no error. Tags from
/// <c>[DcbTag]</c> members and tag rules survived only because the bulk import re-derives them (#6231).
/// </summary>
public class Bug_6234_migration_carries_explicit_tags
{
    private const string TenantA = "bug6234_a";
    private const string TenantB = "bug6234_b";

    private static DocumentStore buildStore(string schema, DcbStorageMode mode, bool partitioned, int lockId)
    {
        return DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            opts.Events.StreamIdentity = StreamIdentity.AsGuid;
            opts.Events.TenancyStyle = TenancyStyle.Conjoined;
            opts.Events.DcbStorageMode = mode;

            if (partitioned)
            {
                opts.Events.UseTenantPartitionedEvents = true;
                opts.Policies.AllDocumentsAreMultiTenanted();
            }

            opts.Events.AddEventType<Bug6234Noted>();
            opts.Events.RegisterTagType<Bug6234StudentId>("bug6234_student");
            opts.Projections.DaemonLockId = lockId;
        });
    }

    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task tags_from_with_tag_survive_the_migration(DcbStorageMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = $"{(mode == DcbStorageMode.HStore ? "h" : "t")}_p{Environment.ProcessId}";
        var sourceSchema = $"bug6234_src_{suffix}";
        var targetSchema = $"bug6234_tgt_{suffix}";

        using var source = buildStore(sourceSchema, mode, partitioned: false, lockId: 76234001);
        using var target = buildStore(targetSchema, mode, partitioned: true, lockId: 76234002);

        await source.Advanced.Clean.CompletelyRemoveAllAsync(ct);
        await target.Advanced.Clean.CompletelyRemoveAllAsync(ct);
        await source.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await target.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var studentA = new Bug6234StudentId(Guid.NewGuid());
        var studentB = new Bug6234StudentId(Guid.NewGuid());

        // Interleaved across the tenants, so the tagged events sit among untagged ones on the shared sequence
        foreach (var (tenant, student) in new[] { (TenantA, studentA), (TenantB, studentB) })
        {
            await using var session = source.LightweightSession(tenant);

            var tagged = session.Events.BuildEvent(new Bug6234Noted("tagged by hand"));
            tagged.WithTag(student);

            session.Events.StartStream(Guid.NewGuid(), new Bug6234Noted("untagged"), tagged,
                new Bug6234Noted("also untagged"));
            await session.SaveChangesAsync(ct);
        }

        // The source answers the tag query, so what follows is about the copy
        await using (var query = source.QuerySession(TenantA))
        {
            (await query.Events.QueryByTagsAsync(new EventTagQuery().Or(studentA), ct)).ShouldHaveSingleItem();
        }

        var migration = new ConjoinedToPartitionedMigration(source, target)
        {
            TenantIds = [TenantA, TenantB],

            // Smaller than the source, so the copy runs over more than one page
            BatchSize = 2
        };

        await migration.ExecuteAsync(ct);

        foreach (var (tenant, student, other) in new[] { (TenantA, studentA, studentB), (TenantB, studentB, studentA) })
        {
            await using var query = target.QuerySession(tenant);

            var events = await query.Events.QueryByTagsAsync(new EventTagQuery().Or(student), includeTags: true, ct);
            var copied = events.ShouldHaveSingleItem();
            copied.Data.ShouldBeOfType<Bug6234Noted>().Text.ShouldBe("tagged by hand");
            copied.Tags.ShouldNotBeNull().ShouldHaveSingleItem().Value.ShouldBe(student);

            (await query.Events.EventsExistAsync(new EventTagQuery().Or(other), ct)).ShouldBeFalse();
        }
    }
}
