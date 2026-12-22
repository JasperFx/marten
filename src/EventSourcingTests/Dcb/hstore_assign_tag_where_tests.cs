#nullable enable
using System;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Marten.Events;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// What only <see cref="DcbStorageMode.HStore"/> does with a retroactive tag. The shared
/// <see cref="JasperFx.Events.ComplianceTests.AssignTagWhereCompliance{TFixture,TOperations,TQuerySession}"/>
/// suite runs over the HStore fixture (<c>hstore_assign_tag_where_compliance</c>) for everything both storages share.
/// The retroactive-tag path uses <see cref="Marten.Events.Operations.AssignTagWhereHstoreOperation"/>
/// which emits <c>UPDATE mt_events SET tags = COALESCE(tags, ''::hstore) || hstore(...)</c>
/// against rows matching the user-supplied WHERE clause.
/// Reuses <see cref="RegionId"/>, <see cref="OrderPlaced"/>, <see cref="OrderShipped"/>,
/// <see cref="OrderCancelled"/> from <c>OrderTagTypes.cs</c>.
/// </summary>
[Collection("OneOffs")]
public class hstore_assign_tag_where_tests: OneOffConfigurationsContext, IAsyncLifetime
{
    private RegionId _eastRegion = null!;
    private RegionId _westRegion = null!;

    public override ValueTask InitializeAsync()
    {
        _eastRegion = new RegionId(Guid.NewGuid());
        _westRegion = new RegionId(Guid.NewGuid());

        StoreOptions(opts =>
        {
            opts.Events.AddEventType<OrderPlaced>();
            opts.Events.AddEventType<OrderShipped>();
            opts.Events.AddEventType<OrderCancelled>();

            opts.Events.DcbStorageMode = DcbStorageMode.HStore;
            opts.Events.RegisterTagType<RegionId>("region");
            opts.Events.RegisterTagType<StudentId>("student");
        });

        return default;
    }

    public override ValueTask DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task assign_tag_where_merges_across_different_tag_types_on_same_event()
    {
        // HStore-specific cross-type merge: retroactively assigning a tag of one type
        // (RegionId) and then a tag of a DIFFERENT type (StudentId) to the same event
        // must merge both keys into the row's hstore rather than overwrite. This is
        // structurally impossible to break in TagTables mode (each tag type lives in
        // its own table) but is a real risk in HStore where a naive UPDATE would
        // replace the entire column. Validated via the `tags || hstore(...)` form.
        var stream1 = Guid.NewGuid();
        theSession.Events.Append(stream1, new OrderPlaced("ORD-1", 100m));
        await theSession.SaveChangesAsync();

        var placedType = theStore.Options.EventGraph.EventMappingFor<OrderPlaced>().EventTypeName;
        var studentTag = new StudentId(Guid.NewGuid());

        await using var session2 = theStore.LightweightSession();
        session2.Events.AssignTagWhere(e => e.EventTypeName == placedType, _eastRegion);
        await session2.SaveChangesAsync();

        await using var session3 = theStore.LightweightSession();
        session3.Events.AssignTagWhere(e => e.EventTypeName == placedType, studentTag);
        await session3.SaveChangesAsync();

        // Both tag types should still find the event — proving the second
        // AssignTagWhere preserved the first one's key in the hstore.
        await using var session4 = theStore.LightweightSession();
        (await session4.Events.QueryByTagsAsync(
            new EventTagQuery().Or<RegionId>(_eastRegion))).Count.ShouldBe(1);
        (await session4.Events.QueryByTagsAsync(
            new EventTagQuery().Or<StudentId>(studentTag))).Count.ShouldBe(1);
    }

    [Fact]
    public async Task assign_tag_where_overwrites_same_tag_type_in_hstore_mode()
    {
        // HStore semantic divergence from TagTables: each hstore key is unique, so
        // retroactively assigning a second value of the SAME tag type to the same
        // event overwrites the prior value rather than adding a second row. Tested
        // here to make the divergence explicit and pin the contract: HStore mode
        // stores at most one tag value per (event, tag type) pair.
        //
        // TagTables mode allows two values of the same tag type on the same event
        // because the underlying table PK is (value, seq_id).
        var stream1 = Guid.NewGuid();
        theSession.Events.Append(stream1, new OrderPlaced("ORD-1", 100m));
        await theSession.SaveChangesAsync();

        var placedType = theStore.Options.EventGraph.EventMappingFor<OrderPlaced>().EventTypeName;

        await using var session2 = theStore.LightweightSession();
        session2.Events.AssignTagWhere(e => e.EventTypeName == placedType, _eastRegion);
        await session2.SaveChangesAsync();

        await using var session3 = theStore.LightweightSession();
        session3.Events.AssignTagWhere(e => e.EventTypeName == placedType, _westRegion);
        await session3.SaveChangesAsync();

        // East was overwritten by west — only west finds the event in HStore mode.
        await using var session4 = theStore.LightweightSession();
        (await session4.Events.QueryByTagsAsync(
            new EventTagQuery().Or<RegionId>(_eastRegion))).Count.ShouldBe(0);
        (await session4.Events.QueryByTagsAsync(
            new EventTagQuery().Or<RegionId>(_westRegion))).Count.ShouldBe(1);
    }
}
