using JasperFx.Events;
using Marten;
using Marten.Storage;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace CoreTests;

/// <summary>
///     marten#6477: <c>DatabaseDescriptor.ServerKey</c> (JasperFx 3.39) is built from <c>ServerName</c> plus <c>Port</c>,
///     so the descriptor carries the port, and two databases on one host but different ports are different servers.
/// </summary>
public class database_descriptor_port
{
    [Theory]
    [InlineData("Host=db1;Database=marten", 5432)]
    [InlineData("Host=db1;Port=5433;Database=marten", 5433)]
    [InlineData("Host=db1:5434,db2;Database=marten", 5434)]
    [InlineData("Host=db1,db2:5435;Port=5436;Database=marten", 5436)]
    [InlineData("Host=[::1]:5437;Database=marten", 5437)]
    public void the_port_comes_from_the_connection_string(string connectionString, int expected)
    {
        MartenDatabase.PortFor(connectionString).ShouldBe(expected);
    }

    [Fact]
    public void the_store_database_descriptor_carries_the_port()
    {
        using var store = DocumentStore.For(ConnectionSource.ConnectionString);

        var descriptor = store.Storage.Database.Describe();

        var expected = new NpgsqlConnectionStringBuilder(ConnectionSource.ConnectionString).Port;
        descriptor.Port.ShouldBe(expected);
        descriptor.ServerKey.ShouldEndWith(":" + expected);
        descriptor.DatabaseName.ShouldNotBeNullOrEmpty();
        descriptor.SchemaOrNamespace.ShouldBe("public");
    }

    [Fact]
    public void two_databases_on_one_host_with_different_ports_are_different_servers()
    {
        using var one = DocumentStore.For("Host=db1;Port=5432;Database=marten");
        using var two = DocumentStore.For("Host=db1;Port=5433;Database=marten");

        one.Storage.Database.Describe().ServerKey.ShouldNotBe(two.Storage.Database.Describe().ServerKey);

        // #6420: which is how the daemon divides the building of new projection versions
        ((IEventDatabase)one.Storage.Database).ServerKey.ShouldBe(one.Storage.Database.Describe().ServerKey);
        ((IEventDatabase)two.Storage.Database).ServerKey.ShouldBe(two.Storage.Database.Describe().ServerKey);
    }
}
