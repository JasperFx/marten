using System;
using System.Linq;
using System.Threading;
using Marten;
using Shouldly;
using Xunit;

namespace CoreTests.Bugs;

/// <summary>
///     https://github.com/JasperFx/marten/issues/6288 and https://github.com/JasperFx/marten/issues/6289.
///     Every document keyed by the same strong-typed id registers that id while its mapping is built,
///     and <c>FindOrCreateValueType</c> checks and then registers. Both used to append another entry
///     for a wrapper type that was already registered, so the registry grew with every document and
///     every contended lookup. Registration is now idempotent per <c>OuterType</c>.
/// </summary>
public partial class mapping_build_regressions
{
    public readonly record struct SharedOrderId(Guid Value);

    public readonly record struct SharedCustomerId(Guid Value);

    public readonly record struct SharedAmount(decimal Value);

    public class OrderDoc<T>
    {
        public SharedOrderId Id { get; set; }
    }

    public class CustomerDoc<T>
    {
        public SharedCustomerId Id { get; set; }
    }

    private static Type[] documentTypes_6288()
    {
        var closers = typeof(object).Assembly.GetExportedTypes()
            .Where(x => x.IsClass && !x.IsAbstract && !x.IsGenericTypeDefinition && !x.IsNested)
            .Take(200)
            .ToArray();

        return closers.Select(x => typeof(OrderDoc<>).MakeGenericType(x))
            .Concat(closers.Select(x => typeof(CustomerDoc<>).MakeGenericType(x)))
            .ToArray();
    }

    private static StoreOptions newOptions()
    {
        var options = new StoreOptions();
        options.Connection("Host=localhost;Database=never_opened");
        return options;
    }

    private static void onManyThreadsAtOnce(Action<int> action, int count)
    {
        using var start = new Barrier(Environment.ProcessorCount);
        var next = -1;

        var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
        {
            start.SignalAndWait();
            int i;
            while ((i = Interlocked.Increment(ref next)) < count)
            {
                action(i);
            }
        })).ToArray();

        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
    }

    [Fact(DisplayName = "CoreTests.Bug_6288_value_type_registry_is_idempotent.concurrent_lazy_builds_of_documents_sharing_an_id_type_register_it_once")]
    public void concurrent_lazy_builds_of_documents_sharing_an_id_type_register_it_once()
    {
        var types = documentTypes_6288();
        var options = newOptions();

        onManyThreadsAtOnce(i => options.Storage.MappingFor(types[i]), types.Length);

        options.ValueTypes.Count(x => x.OuterType == typeof(SharedOrderId)).ShouldBe(1);
        options.ValueTypes.Count(x => x.OuterType == typeof(SharedCustomerId)).ShouldBe(1);
        options.ValueTypes.Select(x => x.OuterType).ShouldBeUnique();

        options.TryFindValueType(typeof(SharedOrderId))
            .ShouldBeSameAs(options.ValueTypes.Single(x => x.OuterType == typeof(SharedOrderId)));
    }

    [Fact(DisplayName = "CoreTests.Bug_6288_value_type_registry_is_idempotent.concurrent_find_or_create_registers_once_and_hands_every_caller_the_same_entry")]
    public void concurrent_find_or_create_registers_once_and_hands_every_caller_the_same_entry()
    {
        var options = newOptions();
        var found = new object[200];

        onManyThreadsAtOnce(i => found[i] = options.FindOrCreateValueType(typeof(SharedAmount)), found.Length);

        options.ValueTypes.Count(x => x.OuterType == typeof(SharedAmount)).ShouldBe(1);

        var registered = options.TryFindValueType(typeof(SharedAmount));
        registered.ShouldNotBeNull();
        found.ShouldAllBe(x => ReferenceEquals(x, registered));
    }

    [Fact(DisplayName = "CoreTests.Bug_6288_value_type_registry_is_idempotent.registering_the_same_value_type_twice_keeps_the_first_entry")]
    public void registering_the_same_value_type_twice_keeps_the_first_entry()
    {
        var options = newOptions();

        var first = options.RegisterValueType<SharedAmount>();
        var second = options.RegisterValueType<SharedAmount>();

        second.ShouldBeSameAs(first);
        options.ValueTypes.Count(x => x.OuterType == typeof(SharedAmount)).ShouldBe(1);
    }

    [Fact(DisplayName = "CoreTests.Bug_6288_value_type_registry_is_idempotent.an_explicit_registration_after_the_id_was_discovered_keeps_the_discovered_entry")]
    public void an_explicit_registration_after_the_id_was_discovered_keeps_the_discovered_entry()
    {
        var options = newOptions();
        options.Storage.MappingFor(typeof(OrderDoc<string>));

        var discovered = options.TryFindValueType(typeof(SharedOrderId));
        discovered.ShouldNotBeNull();

        options.RegisterValueType<SharedOrderId>().ShouldBeSameAs(discovered);
        options.ValueTypes.Count(x => x.OuterType == typeof(SharedOrderId)).ShouldBe(1);
    }

    [Fact(DisplayName = "CoreTests.Bug_6288_value_type_registry_is_idempotent.an_unregistered_type_is_not_found")]
    public void an_unregistered_type_is_not_found()
    {
        newOptions().TryFindValueType(typeof(SharedAmount)).ShouldBeNull();
    }
}
