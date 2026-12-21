using System;
using System.Threading.Tasks;
using EventSourcingTests.Aggregation;
using EventSourcingTests.FetchForWriting;
using JasperFx.Core;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Xunit;

namespace EventSourcingTests;

/// <summary>
/// One store per append mode and stream identity the tests use, all with mandatory stream types, shared by every
/// test that uses it instead of a new store and a dropped schema per test (#6364).
/// </summary>
public class MandatoryStreamTypeFixture: MultiStoreFixture
{
    public MandatoryStreamTypeFixture(): base("mandatorytype")
    {
        foreach (var identity in new[] { StreamIdentity.AsGuid, StreamIdentity.AsString })
        {
            // null leaves the append mode at the store's default, as the tests that do not name one did
            foreach (EventAppendMode? mode in new EventAppendMode?[]
                     {
                         null, EventAppendMode.Rich, EventAppendMode.Quick, EventAppendMode.QuickWithServerTimestamps
                     })
            {
                Profile(KeyFor(mode?.ToString() ?? "default", identity), opts =>
                {
                    opts.NameDataLength = 100;
                    if (mode.HasValue) opts.Events.AppendMode = mode.Value;
                    opts.Events.StreamIdentity = identity;
                    opts.Events.UseMandatoryStreamTypeDeclaration = true;
                });
            }
        }
    }
}

public class mandatory_stream_type_behavior : MultiStoreContext<MandatoryStreamTypeFixture>
{
    public mandatory_stream_type_behavior(MandatoryStreamTypeFixture fixture): base(fixture)
    {
    }

    private void configure(EventAppendMode? mode, StreamIdentity identity)
    {
        UseProfile(MultiStoreFixture.KeyFor(mode?.ToString() ?? "default", identity));
    }

    [Fact]
    public void reject_new_stream_if_stream_type_is_omitted_for_guid_identity()
    {
        configure(null, StreamIdentity.AsGuid);

        Should.Throw<StreamTypeMissingException>(() =>
        {
            theSession.Events.StartStream(Guid.NewGuid(), new object[] { new AEvent() });
        });

        Should.Throw<StreamTypeMissingException>(() =>
        {
            theSession.Events.StartStream(new object[] { new AEvent() });
        });

        Should.Throw<StreamTypeMissingException>(() =>
        {
            theSession.Events.StartStream(new AEvent());
        });
    }

    [Fact]
    public void reject_new_stream_if_stream_type_is_omitted_for_string_identity()
    {
        configure(null, StreamIdentity.AsString);

        Should.Throw<StreamTypeMissingException>(() =>
        {
            theSession.Events.StartStream(Guid.NewGuid().ToString(), new object[] { new AEvent() });
        });

        Should.Throw<StreamTypeMissingException>(() =>
        {
            theSession.Events.StartStream(Guid.NewGuid().ToString(), new AEvent());
        });
    }

    [Theory]
    [InlineData(EventAppendMode.Rich, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.Rich, StreamIdentity.AsString)]
    [InlineData(EventAppendMode.Quick, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.Quick, StreamIdentity.AsString)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, StreamIdentity.AsString)]
    public async Task throw_on_append_with_no_existing_stream(EventAppendMode mode, StreamIdentity identity)
    {
        configure(mode, identity);

        object streamId = identity == StreamIdentity.AsGuid ? Guid.NewGuid() : Guid.NewGuid().ToString();

        // A plain Append that declares no aggregate type
        appendTo(theSession, streamId, new AEvent());

        var ex = await Should.ThrowAsync<NonExistentStreamException>(async () =>
        {
            await theSession.SaveChangesAsync();
        });

        // marten#6325: the message says what actually happened, and does not blame AppendOptimistic or
        // AppendExclusive, neither of which was called
        ex.ShouldBeOfType<MandatoryStreamTypeAppendException>();
        ex.Id.ShouldBe(streamId);
        ex.Message.ShouldContain($"Event stream '{streamId}' does not exist");
        ex.Message.ShouldContain(nameof(EventGraph.UseMandatoryStreamTypeDeclaration));
        ex.Message.ShouldContain("StartStream<T>()");
        ex.Message.ShouldContain("StreamAction.AggregateType");
        ex.Message.ShouldNotContain("AppendOptimistic");
        ex.Message.ShouldNotContain("AppendExclusive");

        // ...and nothing was written
        await using var query = theStore.QuerySession();
        (await fetchStateAsync(query, streamId)).ShouldBeNull();
        (await readStreamTypeColumnAsync(streamId)).ShouldBeNull();
    }

    /// <summary>
    ///     marten#6325: an Append whose StreamAction carries an AggregateType has declared its stream type, so
    ///     under UseMandatoryStreamTypeDeclaration it starts a missing stream (Wolverine's
    ///     <c>Storage.AppendEvents&lt;T&gt;</c> does exactly this), and the new mt_streams row records that type
    ///     just as StartStream&lt;T&gt; would.
    /// </summary>
    [Theory]
    [InlineData(EventAppendMode.Rich, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.Rich, StreamIdentity.AsString)]
    [InlineData(EventAppendMode.Quick, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.Quick, StreamIdentity.AsString)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.QuickWithServerTimestamps, StreamIdentity.AsString)]
    public async Task append_with_a_declared_aggregate_type_starts_the_stream(EventAppendMode mode, StreamIdentity identity)
    {
        configure(mode, identity);

        object streamId = identity == StreamIdentity.AsGuid ? Guid.NewGuid() : Guid.NewGuid().ToString();

        await using (var session = theStore.LightweightSession())
        {
            var action = appendTo(session, streamId, new AEvent(), new BEvent());
            action.ActionType.ShouldBe(StreamActionType.Append);
            action.AggregateType = typeof(SimpleAggregate);

            await session.SaveChangesAsync();
        }

        // The stream type column is written on insert, as StartStream<SimpleAggregate> would write it
        (await readStreamTypeColumnAsync(streamId)).ShouldBe(theStore.Events.AggregateAliasFor(typeof(SimpleAggregate)));

        await using (var query = theStore.QuerySession())
        {
            var state = await fetchStateAsync(query, streamId);
            state.ShouldNotBeNull();
            state.Version.ShouldBe(2);
            state.AggregateType.ShouldBe(typeof(SimpleAggregate));
        }

        // The stream exists now, so a later undeclared Append is an ordinary append
        await using (var session = theStore.LightweightSession())
        {
            appendTo(session, streamId, new CEvent());
            await session.SaveChangesAsync();
        }

        await using (var query = theStore.QuerySession())
        {
            var state = await fetchStateAsync(query, streamId);
            state.ShouldNotBeNull();
            state.Version.ShouldBe(3);
            state.AggregateType.ShouldBe(typeof(SimpleAggregate));
        }
    }

    [Theory]
    [InlineData(StreamIdentity.AsGuid)]
    [InlineData(StreamIdentity.AsString)]
    public async Task append_optimistic_to_a_missing_stream_still_names_append_optimistic(StreamIdentity identity)
    {
        configure(null, identity);

        var ex = await Should.ThrowAsync<NonExistentStreamException>(async () =>
        {
            if (identity == StreamIdentity.AsGuid)
            {
                await theSession.Events.AppendOptimistic(Guid.NewGuid(), new AEvent());
            }
            else
            {
                await theSession.Events.AppendOptimistic(Guid.NewGuid().ToString(), new AEvent());
            }
        });

        ex.ShouldNotBeOfType<MandatoryStreamTypeAppendException>();
        ex.Message.ShouldContain("AppendOptimistic");
    }

    private static StreamAction appendTo(IDocumentSession session, object streamId, params object[] events)
    {
        return streamId is Guid id
            ? session.Events.Append(id, events)
            : session.Events.Append((string)streamId, events);
    }

    private static Task<StreamState?> fetchStateAsync(IQuerySession session, object streamId)
    {
        return streamId is Guid id
            ? session.Events.FetchStreamStateAsync(id)
            : session.Events.FetchStreamStateAsync((string)streamId);
    }

    private async Task<string?> readStreamTypeColumnAsync(object streamId)
    {
        await using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"select type from {theStore.Events.DatabaseSchemaName}.mt_streams where id = @id", conn);
        cmd.Parameters.AddWithValue("id", streamId);
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : (string?)value;
    }

    [Theory]
    [InlineData(EventAppendMode.Rich, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.Rich, StreamIdentity.AsString)]
    [InlineData(EventAppendMode.Quick, StreamIdentity.AsGuid)]
    [InlineData(EventAppendMode.Quick, StreamIdentity.AsString)]
    public async Task happy_path_append_event_after_the_stream_exists(EventAppendMode mode, StreamIdentity identity)
    {
        configure(mode, identity);

        if (identity == StreamIdentity.AsGuid)
        {
            var streamId = Guid.NewGuid();
            theSession.Events.StartStream<SimpleAggregate>(streamId, new BEvent());
            await theSession.SaveChangesAsync();
            theSession.Events.Append(streamId, new AEvent());
            await theSession.SaveChangesAsync();
        }
        else
        {
            var streamId = Guid.NewGuid().ToString();
            theSession.Events.StartStream<SimpleAggregate>(streamId, new BEvent());
            await theSession.SaveChangesAsync();
            theSession.Events.Append(streamId, new AEvent());
            await theSession.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task happy_path_usage_with_guid()
    {
        configure(null, StreamIdentity.AsGuid);

        theSession.Events.StartStream<MyAggregate>(Guid.NewGuid(), new AEvent());

        await theSession.SaveChangesAsync();
    }

    [Fact]
    public async Task happy_path_usage_with_string()
    {
        configure(null, StreamIdentity.AsString);

        theSession.Events.StartStream<MyAggregate>(Guid.NewGuid().ToString(), new AEvent());

        await theSession.SaveChangesAsync();
    }

    public static void configure_mandatory_stream_type()
    {
        #region sample_usemandatorystreamtypedeclaration

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddMarten(opts =>
        {
            opts.Connection(builder.Configuration.GetConnectionString("marten"));

            // Force users to supply a stream type on StartStream, and disallow
            // appending events if the stream does not already exist, unless
            // the append itself declares the stream type
            opts.Events.UseMandatoryStreamTypeDeclaration = true;
        });

        #endregion
    }
}
