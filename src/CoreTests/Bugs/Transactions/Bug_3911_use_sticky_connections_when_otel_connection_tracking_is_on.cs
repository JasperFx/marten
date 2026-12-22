using System.Threading;
using Marten.Testing.Harness;
using System.Threading.Tasks;
using Marten.Services;
using Shouldly;
using Xunit;

namespace CoreTests.Bugs;

public partial class session_and_transaction_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "CoreTests.Bugs.Bug_3911_use_sticky_connections_when_otel_connection_tracking_is_on.do_not_blow_up")]
    public async Task do_not_blow_up_3911()
    {
        StoreOptions(opts => opts.OpenTelemetry.TrackConnections = TrackLevel.Verbose);

        // The session owns the connection, so it is not disposed here
        var conn = await theSession.GetConnectionAsync();
        conn.ShouldNotBeNull();
    }

    [Fact(DisplayName = "CoreTests.Bugs.Bug_3911_use_sticky_connections_when_otel_connection_tracking_is_on.do_not_blow_up_starting_an_async_transaction")]
    public async Task do_not_blow_up_starting_an_async_transaction()
    {
        StoreOptions(opts => opts.OpenTelemetry.TrackConnections = TrackLevel.Verbose);

        await theSession.BeginTransactionAsync(CancellationToken.None);

    }
}
