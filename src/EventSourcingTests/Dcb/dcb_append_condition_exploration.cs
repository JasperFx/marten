#nullable enable
using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

public record ExplorationSeriesId(Guid Value);

public record ExplorationInvoiceCreated(int Number);
public record ExplorationInvoiceViewed(string By);

[BoundaryAggregate]
public class ExplorationInvoiceSeries
{
    public int Highest { get; set; }

    public void Apply(ExplorationInvoiceCreated e) => Highest = Math.Max(Highest, e.Number);
}

// #5887 exploratory run: behaviours adapted from other DCB implementations' test suites (the
// dcb.events examples, AxonFramework's StorageEngineTestSuite, Happenstance's contract rules,
// wwwision/dcb-eventstore(-doctrine), kraken-tech/dcb-event-store, UmaDB / pyeventsourcing),
// restated against Marten's API. Each test names the case it adapts. Shapes Marten's EventTagQuery
// cannot express -- several tags AND'd inside one condition, a condition with no tag at all, an
// explicit `after` position -- are left out rather than approximated.
//
// The store-agnostic facts that used to live here run for every Critter Stack store in
// JasperFx.Events.ComplianceTests' DcbAppendConditionCompliance (dcb_append_condition_compliance).
// What stays is Marten's own: the version rows a rejected append must leave alone. The TagValue conflict scope rows
// (disjoint boundaries, the in-flight event, the raced username, invoice numbers and course subscriptions) run in the
// same suite over the TagValue scope fixtures since JasperFx 3.42 (marten#6412 item 4):
// tag_value_scope_dcb_append_condition_compliance and hstore_tag_value_scope_dcb_append_condition_compliance.
[Collection("OneOffs")]
public class dcb_append_condition_exploration: OneOffConfigurationsContext
{
    private DocumentStore Use(DcbConflictScope scope, DcbStorageMode mode = DcbStorageMode.TagTables)
    {
        return StoreOptions(opts =>
        {
            opts.Events.AddEventType<ExplorationInvoiceCreated>();
            opts.Events.AddEventType<ExplorationInvoiceViewed>();

            opts.Events.RegisterTagType<ExplorationSeriesId>("x_series");

            opts.Events.DcbStorageMode = mode;
            opts.Events.DcbConflictScope = scope;

            // Deadlocks must fail, not commit on a retry -- see Bug_5887_boundary_check_does_not_bump_what_it_reads
            opts.ConfigureWritePolly(_ => { });
        });
    }

    private static IEvent Build<T>(IDocumentSession session, T data, params object[] tags) where T : notnull
    {
        var e = session.Events.BuildEvent(data);
        e.WithTag(tags);
        return e;
    }

    // Happenstance / kraken / sliceworkz: a rejected append writes nothing -- not its events, not its
    // tags, and not the version bumps its events would have made.
    [Theory]
    [InlineData(DcbStorageMode.TagTables)]
    [InlineData(DcbStorageMode.HStore)]
    public async Task a_rejected_append_writes_nothing(DcbStorageMode mode)
    {
        var store = Use(DcbConflictScope.TagValueAndEventType, mode);
        var series = new ExplorationSeriesId(Guid.NewGuid());
        var query = new EventTagQuery().Or(series).AndEventsOfType<ExplorationInvoiceCreated>();

        await using var loser = store.LightweightSession();
        var boundary = await loser.Events.FetchForWritingByTags<ExplorationInvoiceSeries>(query);

        await using (var winner = store.LightweightSession())
        {
            var b = await winner.Events.FetchForWritingByTags<ExplorationInvoiceSeries>(query);
            b.AppendOne(Build(winner, new ExplorationInvoiceCreated(1), series));
            await winner.SaveChangesAsync();
        }

        var versionsBefore = await VersionsAsync(series.Value.ToString());

        boundary.AppendOne(Build(loser, new ExplorationInvoiceCreated(1), series));
        boundary.AppendOne(Build(loser, new ExplorationInvoiceViewed("loser"), series));
        await Should.ThrowAsync<DcbConcurrencyException>(() => loser.SaveChangesAsync());

        await using var check = store.LightweightSession();
        (await check.Events.QueryByTagsAsync(new EventTagQuery().Or(series))).Count.ShouldBe(1);
        (await VersionsAsync(series.Value.ToString())).ShouldBe(versionsBefore);
    }

    private async Task<string> VersionsAsync(string tagValue)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select coalesce(string_agg(tag_table || '=' || version, ',' order by tag_table), '') from {SchemaName}.mt_dcb_tag_version where tag_value = @value";
        cmd.Parameters.AddWithValue("value", tagValue);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
