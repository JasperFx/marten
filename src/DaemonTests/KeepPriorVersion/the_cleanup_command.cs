using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.CommandLine;
using Marten;
using Marten.Testing.Harness;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: 'projections cleanup' as an operator runs it, with the application that is deployed
/// </summary>
public class the_cleanup_command: CompositeContext
{
    private Task<bool> cleanup(uint version, bool yes) => new ProjectionsCommand().Execute(new ProjectionInput
    {
        Action = ProjectionAction.cleanup,
        ProjectionName = "Orders",
        VersionFlag = version,
        YesFlag = yes,
        HostBuilder = Host.CreateDefaultBuilder().ConfigureServices(services => services.AddMarten(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = SchemaName;
            opts.DisableNpgsqlLogging = true;
            Orders(opts, "release 3", 3, p => p.KeepPriorVersion(2));
        }))
    });

    private Task<string[]> tables() =>
        List($"select tablename from pg_tables where schemaname = '{SchemaName}' and tablename like 'mt_doc_order%' order by 1");

    [Fact]
    public async Task removes_a_retired_version_and_no_other()
    {
        StoreOptions(opts => Orders(opts, "release 1", 1));
        await Place(Guid.NewGuid(), "blue", 1);
        await CatchUp();
        for (uint version = 2; version < 4; version++)
        {
            var number = version;
            await Replace(opts => Orders(opts, "release " + number, number, p => p.KeepPriorVersion(number - 1)));
            await CatchUp();
        }

        var all = await tables();
        all.Length.ShouldBe(6);

        // The command runs next to the application, which goes on
        (await cleanup(1, true)).ShouldBeFalse();
        (await tables()).ShouldBe(all);

        await NothingRunsTheOneBefore(2);

        // It ran a moment ago
        (await cleanup(1, true)).ShouldBeFalse();
        (await tables()).ShouldBe(all);

        await List($"update {SchemaName}.mt_event_progression set last_updated = last_updated - interval '10 minutes'");
        (await cleanup(2, true)).ShouldBeFalse();
        (await cleanup(3, true)).ShouldBeFalse();
        (await tables()).ShouldBe(all);

        (await cleanup(1, true)).ShouldBeTrue();
        (await tables()).ShouldBe(["mt_doc_order_2", "mt_doc_order_3", "mt_doc_orderdetail_2", "mt_doc_orderdetail_3"]);
        (await Progress()).ShouldAllBe(x => x.Contains(":V2:") || x.Contains(":V3:"));

        // Again is fine
        (await cleanup(1, true)).ShouldBeTrue();
    }
}
