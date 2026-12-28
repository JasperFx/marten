#nullable enable
using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Bugs;

// Registered with RegisterValueType, so LINQ reads and binds it as the Guid it wraps
public readonly record struct SerializerFreezeRegisteredId(Guid Value);

// Not registered, and no converter, so System.Text.Json writes it as {"Value": ...}
public readonly record struct SerializerFreezePlainId(Guid Value);

public class SerializerFreezeDoc
{
    public Guid Id { get; set; }
    public SerializerFreezeRegisteredId Registered { get; set; }
    public SerializerFreezePlainId Plain { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
///     Parity with polecat#1295, where a LINQ query through a value-type wrapper member made the store's own
///     <c>JsonSerializerOptions</c> read-only as a side effect of looking up the wrapper's JSON shape, so a later
///     <see cref="SystemTextJsonSerializer.Configure" /> call threw. Each fact runs a query (over an empty table, so
///     nothing is serialized or deserialized for the documents themselves) and then configures the serializer.
/// </summary>
public class linq_leaves_the_serializer_options_configurable: OneOffConfigurationsContext
{
    private SystemTextJsonSerializer buildStore()
    {
        var serializer = new SystemTextJsonSerializer();
        StoreOptions(opts =>
        {
            opts.Serializer(serializer);
            opts.RegisterValueType(typeof(SerializerFreezeRegisteredId));
            opts.Schema.For<SerializerFreezeDoc>();
        });

        return serializer;
    }

    private static void configureAgain(SystemTextJsonSerializer serializer)
        => Should.NotThrow(() => serializer.Configure(o => o.NumberHandling = JsonNumberHandling.AllowReadingFromString));

    [Fact]
    public async Task the_control_a_plain_member_query_leaves_the_options_configurable()
    {
        var serializer = buildStore();

        await using var query = theStore.QuerySession();
        (await query.Query<SerializerFreezeDoc>().Where(x => x.Name == "nobody").ToListAsync()).ShouldBeEmpty();

        configureAgain(serializer);
    }

    [Fact]
    public async Task a_query_through_a_registered_value_type_leaves_the_options_configurable()
    {
        var serializer = buildStore();

        var id = new SerializerFreezeRegisteredId(Guid.NewGuid());
        await using var query = theStore.QuerySession();
        (await query.Query<SerializerFreezeDoc>().Where(x => x.Registered == id).ToListAsync()).ShouldBeEmpty();

        configureAgain(serializer);
    }

    [Fact]
    public async Task a_query_through_an_unregistered_value_type_inner_member_leaves_the_options_configurable()
    {
        var serializer = buildStore();

        var id = Guid.NewGuid();
        await using var query = theStore.QuerySession();
        (await query.Query<SerializerFreezeDoc>().Where(x => x.Plain.Value == id).ToListAsync()).ShouldBeEmpty();

        configureAgain(serializer);
    }

    // Not covered here: x.Plain == plain on an unregistered value type. #6332 compares it by serializing the value
    // with the store's own serializer, and System.Text.Json makes options read-only on their first serialization,
    // as storing any document does.
}
