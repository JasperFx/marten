using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Marten;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     A build that takes every connection of a small pool holds up what is served, so it has to know how many there are
/// </summary>
public class the_connections_a_build_may_use
{
    [Theory]
    [InlineData("Maximum Pool Size=3", 3)]
    [InlineData("Maximum Pool Size=1", 1)]
    [InlineData("", 100)]
    [InlineData("Pooling=false", null)]
    public async Task a_database_knows_the_size_of_its_pool(string settings, int? expected)
    {
        await using var store = DocumentStore.For($"{ConnectionSource.ConnectionString};{settings}");

        ((IEventDatabase)store.Tenancy.Default.Database).MaxConnections.ShouldBe(expected);
    }

    [Fact]
    public async Task the_same_for_a_data_source_of_the_application()
    {
        await using var dataSource = NpgsqlDataSource.Create($"{ConnectionSource.ConnectionString};Maximum Pool Size=3");
        await using var store = DocumentStore.For(x => x.Connection(dataSource));

        ((IEventDatabase)store.Tenancy.Default.Database).MaxConnections.ShouldBe(3);
    }

    [Fact]
    public async Task a_daemon_gives_its_builds_half_of_them()
    {
        await using var store = DocumentStore.For($"{ConnectionSource.ConnectionString};Maximum Pool Size=7");
        using var daemon = await store.BuildProjectionDaemonAsync();

        ((IDaemonRuntime)daemon).BuildConnections!.CurrentCount.ShouldBe(3);
    }
}
