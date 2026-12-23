using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Marten;
using Marten.Schema;
using Marten.Services;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: an earlier release built the table of the prior version, and it is never altered. The current code
///     works with what that table has.
/// </summary>
public class the_table_of_the_prior_version: KeepPriorVersionContext
{
    private readonly Guid _stream = Guid.NewGuid();

    private async Task startWith(Action<StoreOptions> release1, Action<StoreOptions> release2)
    {
        Release1(release1);
        await Append(_stream, new Counted(1), new Labelled("blue"));
        await CatchUp();

        Release2(release2);
    }

    [Fact]
    public async Task a_new_duplicated_field_is_read_from_the_json()
    {
        await startWith(null, opts => opts.Schema.For<Tally>().Duplicate(x => x.Label));
        var before = await ColumnsOf("mt_doc_tally");

        await CatchUp();
        await Append(_stream, new Counted(2));
        await CatchUp();

        await using (var session = theStore.QuerySession())
        {
            var query = session.Query<Tally>().Where(x => x.Label == "blue");
            query.ToCommand().CommandText.ShouldContain("d.data ->> 'Label'");
            (await query.SingleAsync()).Total.ShouldBe(3);
        }

        await using (var session = theStore.QuerySession(Reading(ProjectionVersionSelector.New("Tally"))))
        {
            var query = session.Query<Tally>().Where(x => x.Label == "blue");
            query.ToCommand().CommandText.ShouldContain("d.label");
            (await query.SingleAsync()).Total.ShouldBe(3);
        }

        (await ColumnsOf("mt_doc_tally")).ShouldBe(before);
        (await ColumnsOf("mt_doc_tally_2")).ShouldContain("label character varying");
    }

    [Fact]
    public async Task a_new_index_is_only_for_the_new_version()
    {
        await startWith(null, opts => opts.Schema.For<Tally>().Index(x => x.Label));
        var before = await IndexesOf("mt_doc_tally");

        await CatchUp();
        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        (await IndexesOf("mt_doc_tally")).ShouldBe(before);
        (await IndexesOf("mt_doc_tally_2")).ShouldContain("mt_doc_tally_2_idx_label");
    }

    [Fact]
    public async Task without_a_host_or_a_daemon()
    {
        // Nothing awaited a comparison with the table before the SQL of this query was written
        await startWith(null, opts => opts.Schema.For<Tally>().Duplicate(x => x.Label));

        await using var session = theStore.QuerySession();
        (await session.Query<Tally>().SingleAsync(x => x.Label == "blue")).WrittenBy.ShouldBe("release 1");
    }

    [Fact]
    public async Task new_metadata_columns_are_only_for_the_new_version()
    {
        await startWith(null, opts => opts.Schema.For<Tally>().Metadata(m =>
        {
            m.CorrelationId.Enabled = true;
            m.CreatedAt.Enabled = true;
        }));
        var before = await ColumnsOf("mt_doc_tally");

        await CatchUp();
        await Append(_stream, new Counted(2));
        await CatchUp();

        await using var session = theStore.QuerySession();
        var tally = await session.LoadAsync<Tally>(_stream);
        tally.Total.ShouldBe(3);
        (await session.MetadataForAsync(tally)).LastModified.ShouldNotBe(default);

        (await ColumnsOf("mt_doc_tally")).ShouldBe(before);
        (await ColumnsOf("mt_doc_tally_2")).ShouldContain("correlation_id character varying");
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task a_duplicated_field_with_another_type()
    {
        await startWith(opts => opts.Schema.For<Tally>().Duplicate(x => x.Total),
            opts => opts.Schema.For<Tally>().Duplicate(x => x.Total, "bigint"));

        await Append(_stream, new Counted(2));
        await CatchUp();

        await using var session = theStore.QuerySession();
        (await session.Query<Tally>().SingleAsync(x => x.Total == 3)).Label.ShouldBe("blue");

        // Not written any more, so it must not be read either
        (await Scalar($"select total from {SchemaName}.mt_doc_tally")).ShouldNotBe(3);
        (await ColumnsOf("mt_doc_tally")).ShouldContain("total integer");
        (await ColumnsOf("mt_doc_tally_2")).ShouldContain("total bigint");
    }

    [Fact]
    public async Task a_field_that_is_not_duplicated_any_more()
    {
        await startWith(opts => opts.Schema.For<Tally>().Duplicate(x => x.Label), null);
        var before = await ColumnsOf("mt_doc_tally");

        await Append(_stream, new Counted(2));
        await CatchUp();

        await using var session = theStore.QuerySession();
        (await session.Query<Tally>().SingleAsync(x => x.Label == "blue")).Total.ShouldBe(3);
        (await ColumnsOf("mt_doc_tally")).ShouldBe(before);
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task a_table_the_current_code_cannot_write_to()
    {
        await startWith(null, opts => opts.Schema.For<Tally>().SoftDeleted());

        var e = await Should.ThrowAsync<InvalidProjectionException>(async () =>
            await theStore.BuildProjectionDaemonAsync());
        e.Message.ShouldContain("has no column 'mt_deleted'");
        e.Message.ShouldContain("The table of a prior version is never altered");
    }
}
