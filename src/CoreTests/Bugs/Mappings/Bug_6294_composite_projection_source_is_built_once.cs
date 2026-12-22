#nullable enable
using System;
using System.Linq;
using System.Threading;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace CoreTests.Bugs;

/// <summary>
///     https://github.com/JasperFx/marten/issues/6294. A projection registered with services inside a composite
///     projection built its source with <c>_inner ??= buildSource(...)</c>, from both the lazy getter and
///     <c>AttachServiceProvider</c>. When the daemon started several shards at once, two sources got built.
/// </summary>
public partial class mapping_build_regressions
{
    public class Bug6294Projection: EventProjection;

    [Fact(DisplayName = "CoreTests.Bug_6294_composite_projection_source_is_built_once.concurrent_first_use_builds_the_source_once")]
    public void concurrent_first_use_builds_the_source_once()
    {
        // One overlap is likely, forty attempts make it a certainty
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var built = 0;
            var services = new ServiceCollection()
                .AddTransient(_ =>
                {
                    Interlocked.Increment(ref built);
                    return new Bug6294Projection();
                })
                .BuildServiceProvider();

            var source = new CompositeProjectionWithServicesSource<Bug6294Projection>(ServiceLifetime.Singleton, null);

            using (var start = new Barrier(Environment.ProcessorCount))
            {
                var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
                {
                    start.SignalAndWait();
                    source.AttachServiceProvider(services);
                    source.ShardNames();
                })).ToArray();

                foreach (var thread in threads) thread.Start();
                foreach (var thread in threads) thread.Join();
            }

            built.ShouldBe(1, $"attempt {attempt}");
        }
    }
}
