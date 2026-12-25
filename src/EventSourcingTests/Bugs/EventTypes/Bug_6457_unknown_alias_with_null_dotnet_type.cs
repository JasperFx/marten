using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using JasperFx.Events;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Xunit;

namespace EventSourcingTests.Bugs
{
    /// <summary>
    /// #6457. An event whose alias the store has not registered was resolved through mt_dotnet_type, which was read
    /// as a non-nullable string. A row another writer left with a NULL there threw InvalidCastException
    /// ("Column 'mt_dotnet_type' is null.") instead of the UnknownEventTypeException every other unresolvable event
    /// gives.
    /// </summary>
    public partial class event_type_regressions
    {
        [Fact(DisplayName = "EventSourcingTests.Bugs.Bug_6457_unknown_alias_with_null_dotnet_type.unknown_alias_with_a_null_dotnet_type")]
        public async Task unknown_alias_with_a_null_dotnet_type()
        {
            var streamId = Guid.NewGuid();
            await using (var session = theStore.LightweightSession())
            {
                session.Events.StartStream(streamId, new AEvent(), new BEvent());
                await session.SaveChangesAsync();
            }

            await using (var conn = new NpgsqlConnection(ConnectionSource.ConnectionString))
            {
                await conn.OpenAsync();
                var command = conn.CreateCommand(
                    $"update {SchemaName}.mt_events set type = 'rerouted_by_another_writer', mt_dotnet_type = NULL " +
                    "where stream_id = :id and version = 2");
                command.AddNamedParameter("id", streamId);
                (await command.ExecuteNonQueryAsync()).ShouldBe(1);
            }

            await using var query = theStore.QuerySession();
            var ex = await Should.ThrowAsync<UnknownEventTypeException>(() => query.Events.FetchStreamAsync(streamId));
            ex.EventTypeName.ShouldBe("rerouted_by_another_writer");
        }
    }
}
