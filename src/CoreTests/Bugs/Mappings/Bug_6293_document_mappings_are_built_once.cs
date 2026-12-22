#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using Marten;
using Marten.Exceptions;
using Marten.Schema;
using Shouldly;
using Xunit;

namespace CoreTests.Bugs;

/// <summary>
///     https://github.com/JasperFx/marten/issues/6293. <c>StorageFeatures.MappingFor</c> checked the cache, built
///     a mapping and swapped it in, so two threads could build two mappings for one type, and the last swap won.
///     It also published the mapping before <c>CompileAndValidate</c>, so a mapping that failed validation was
///     visible to every other thread and stayed cached.
/// </summary>
public partial class mapping_build_regressions
{
    public class OncePerTypeDoc
    {
        public Guid Id { get; set; }
    }

    public class InvalidDoc
    {
        public Guid Id { get; set; }
        public string Tenant { get; set; } = string.Empty;
    }

    private static StoreOptions newOptions_6293()
    {
        var options = new StoreOptions();
        options.Connection("Host=localhost;Database=never_opened");
        return options;
    }

    private static void onManyThreadsAtOnce(Action action)
    {
        using var start = new Barrier(Environment.ProcessorCount);

        var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
        {
            start.SignalAndWait();
            action();
        })).ToArray();

        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
    }

    [Fact(DisplayName = "CoreTests.Bug_6293_document_mappings_are_built_once.concurrent_first_use_of_one_document_type_builds_one_mapping")]
    public void concurrent_first_use_of_one_document_type_builds_one_mapping()
    {
        // One store overlaps two builds most of the time; forty make it a certainty
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var options = newOptions_6293();

            var builds = 0;
            options.Storage.BuilderFor<OncePerTypeDoc>().Alter = _ => Interlocked.Increment(ref builds);

            var mappings = new ConcurrentBag<DocumentMapping>();
            var found = new ConcurrentBag<IDocumentMapping>();

            onManyThreadsAtOnce(() =>
            {
                mappings.Add(options.Storage.MappingFor(typeof(OncePerTypeDoc)));
                found.Add(options.Storage.FindMapping(typeof(OncePerTypeDoc)));
            });

            builds.ShouldBe(1, $"attempt {attempt}");

            var published = options.Storage.MappingFor(typeof(OncePerTypeDoc));
            mappings.ShouldAllBe(x => ReferenceEquals(x, published));
            found.ShouldAllBe(x => ReferenceEquals(x, published));
        }
    }

    [Fact(DisplayName = "CoreTests.Bug_6293_document_mappings_are_built_once.a_mapping_that_fails_validation_is_never_published")]
    public void a_mapping_that_fails_validation_is_never_published()
    {
        var options = newOptions_6293();
        options.Schema.For<InvalidDoc>().Metadata(m => m.TenantId.MapTo(x => x.Tenant));

        // It used to be published before it was validated: the first caller got the error, and every later
        // caller the invalid mapping
        Should.Throw<InvalidDocumentException>(() => options.Storage.MappingFor(typeof(InvalidDoc)));
        Should.Throw<InvalidDocumentException>(() => options.Storage.MappingFor(typeof(InvalidDoc)));
        Should.Throw<InvalidDocumentException>(() => options.Storage.FindMapping(typeof(InvalidDoc)));

        options.Storage.AllDocumentMappings.ShouldNotContain(x => x.DocumentType == typeof(InvalidDoc));
    }
}
