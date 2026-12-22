using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Events.Schema;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests;

public class event_store_with_string_identifiers_for_stream: OneOffConfigurationsContext
{
    public event_store_with_string_identifiers_for_stream()
    {
        StoreOptions(storeOptions =>
        {
            #region sample_eventstore-configure-stream-identity
            storeOptions.Events.StreamIdentity = StreamIdentity.AsString;
            storeOptions.Projections.Snapshot<QuestPartyWithStringIdentifier>(SnapshotLifecycle.Async);
            #endregion
        });
    }

    [Fact]
    public void use_string_id_if_as_string_identifiers()
    {
        var events = new EventGraph(new StoreOptions()) { StreamIdentity = StreamIdentity.AsString };

        var table = new StreamsTable(events);

        // The primary key also has is_archived under archived-stream partitioning
        var pk = table.Columns.Single(x => x.Name == "id");

        pk.IsPrimaryKey.ShouldBeTrue();
        pk.Type.ShouldBe("varchar");
        table.Columns[0].Name.ShouldBe("id");
    }

    [Fact]
    public void smoke_test_being_able_to_create_database_objects()
    {
        theStore.Tenancy.Default.Database.EnsureStorageExists(typeof(EventGraph));
    }

    // ported: the append / fetch-stream / fetch-state behaviour these four tests asserted
    // (try_to_insert_event_with_string_identifiers, _non_typed, fetch_state, fetch_state_async) now
    // lives in JasperFx.Events.ComplianceTests.StringStreamIdentityCompliance, which asserts more of
    // it -- event count, versions, payload type, and the unknown-key null. fetch_state and
    // fetch_state_async were also byte-identical to each other apart from `using` vs `await using`.
    //
    // Kept here deliberately: the two DDL tests above (varchar primary key on mt_streams, storage
    // creation), which are PostgreSQL storage layout and out of compliance scope; and the
    // sample_eventstore-configure-stream-identity doc region in the constructor.
    // store_on_multiple_streams_at_a_time moved to EventAppendCompliance
    // (several_string_keyed_streams_commit_in_one_unit_of_work, jasperfx#1472).
}
