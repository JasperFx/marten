using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Shouldly;
using Xunit;

namespace CoreTests.Bugs;

/// <summary>
///     https://github.com/JasperFx/marten/issues/6284.
///     Document mappings are built lazily, on whichever thread first asks for the type, and building one
///     with a strong-typed id registers that id on <c>StoreOptions.ValueTypes</c>. That registry was a
///     plain <c>List&lt;T&gt;</c>: two builds on different threads could leave a null element in it, after
///     which every LINQ member lookup threw <see cref="NullReferenceException" /> until the process was
///     restarted.
/// </summary>
public partial class mapping_build_regressions
{
    public readonly record struct RaceId<T>(Guid Value);

    public class RaceDoc<T>
    {
        public RaceId<T> Id { get; set; }
    }

    public class DocWhoseBuildThrows
    {
        public Guid Id { get; set; }
    }

    private static Type[] documentTypes()
    {
        return typeof(object).Assembly.GetExportedTypes()
            .Where(x => x.IsClass && !x.IsAbstract && !x.IsGenericTypeDefinition && !x.IsNested)
            .Take(400)
            .Select(x => typeof(RaceDoc<>).MakeGenericType(x))
            .ToArray();
    }

    [Fact(DisplayName = "CoreTests.Bug_6284_concurrent_lazy_mapping_builds.value_types_survive_mappings_built_on_many_threads_at_once")]
    public void value_types_survive_mappings_built_on_many_threads_at_once()
    {
        var types = documentTypes();

        // A lost write needs one List<T>.Add to grow the array while another is writing, so one
        // store is not a reliable repro. Forty are.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var options = new StoreOptions();
            options.Connection("Host=localhost;Database=never_opened");

            using var start = new Barrier(Environment.ProcessorCount);
            var next = -1;

            var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                int i;
                while ((i = Interlocked.Increment(ref next)) < types.Length)
                {
                    options.Storage.MappingFor(types[i]);
                }
            })).ToArray();

            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();

            var registered = options.ValueTypes.ToArray();
            registered.ShouldAllBe(x => x != null);

            var idTypes = registered.Select(x => x.OuterType).ToHashSet();
            foreach (var type in types)
            {
                idTypes.ShouldContain(type.GetProperty("Id")!.PropertyType);
            }
        }
    }

    [Fact(DisplayName = "CoreTests.Bug_6284_concurrent_lazy_mapping_builds.value_types_can_be_read_while_mappings_are_being_built")]
    public async Task value_types_can_be_read_while_mappings_are_being_built()
    {
        var types = documentTypes();
        var options = new StoreOptions();
        options.Connection("Host=localhost;Database=never_opened");

        using var done = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reader = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                options.TryFindValueType(typeof(mapping_build_regressions)).ShouldBeNull();
                started.TrySetResult();
            }
        });

        try
        {
            // The reader has to be looking before the first build, or the two never overlap.
            // WhenAny so a reader that throws straight away fails the test instead of hanging it.
            await Task.WhenAny(started.Task, reader);

            Parallel.ForEach(types, type => options.Storage.MappingFor(type));
        }
        finally
        {
            done.Cancel();
        }

        await reader;
    }

    [Fact(DisplayName = "CoreTests.Bug_6284_concurrent_lazy_mapping_builds.a_failed_build_is_not_reported_as_a_cycle_the_next_time")]
    public void a_failed_build_is_not_reported_as_a_cycle_the_next_time()
    {
        var options = new StoreOptions();
        options.Connection("Host=localhost;Database=never_opened");
        options.Storage.BuilderFor<DocWhoseBuildThrows>().Alter = _ => throw new DivideByZeroException("boom");

        Should.Throw<DivideByZeroException>(() => options.Storage.MappingFor(typeof(DocWhoseBuildThrows)));

        // Same thread, so the same thread-local "currently building" list
        Should.Throw<DivideByZeroException>(() => options.Storage.MappingFor(typeof(DocWhoseBuildThrows)));
    }
}
