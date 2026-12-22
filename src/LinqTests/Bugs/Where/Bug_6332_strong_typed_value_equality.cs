#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Exceptions;
using Marten.Newtonsoft;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using StjConverter = System.Text.Json.Serialization.JsonConverterAttribute;

namespace LinqTests.Bugs;

// A strong-typed value whose converter writes the bare value, as the Wolverine 7.2 HotelManagement rehearsal's
// GuestEmail did, so a document stores {"Email": "a@b.com"} with no Value member
[StjConverter(typeof(Bug6332BareEmailConverter))]
[Newtonsoft.Json.JsonConverter(typeof(Bug6332BareEmailNewtonsoftConverter))]
public readonly record struct Bug6332BareEmail(string Value)
{
    public static bool operator >(Bug6332BareEmail left, Bug6332BareEmail right)
        => string.CompareOrdinal(left.Value, right.Value) > 0;

    public static bool operator <(Bug6332BareEmail left, Bug6332BareEmail right)
        => string.CompareOrdinal(left.Value, right.Value) < 0;
}

public class Bug6332BareEmailConverter: System.Text.Json.Serialization.JsonConverter<Bug6332BareEmail>
{
    public override Bug6332BareEmail Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, Bug6332BareEmail value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

public class Bug6332BareEmailNewtonsoftConverter: Newtonsoft.Json.JsonConverter<Bug6332BareEmail>
{
    public override void WriteJson(Newtonsoft.Json.JsonWriter writer, Bug6332BareEmail value,
        Newtonsoft.Json.JsonSerializer serializer)
        => writer.WriteValue(value.Value);

    public override Bug6332BareEmail ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType,
        Bug6332BareEmail existingValue, bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer)
        => new((string)reader.Value!);
}

[StjConverter(typeof(Bug6332BareRoomConverter))]
public readonly record struct Bug6332BareRoom(int Value);

public class Bug6332BareRoomConverter: System.Text.Json.Serialization.JsonConverter<Bug6332BareRoom>
{
    public override Bug6332BareRoom Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetInt32());

    public override void Write(Utf8JsonWriter writer, Bug6332BareRoom value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value.Value);
}

[StjConverter(typeof(Bug6332RegisteredEmailConverter))]
public readonly record struct Bug6332RegisteredEmail(string Value);

public class Bug6332RegisteredEmailConverter: System.Text.Json.Serialization.JsonConverter<Bug6332RegisteredEmail>
{
    public override Bug6332RegisteredEmail Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, Bug6332RegisteredEmail value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

public class Bug6332Subscriber
{
    public Guid Id { get; set; }
    public Bug6332RegisteredEmail Email { get; set; }
}

// No converter: stored as {"Value": "a@b.com"}
public readonly record struct Bug6332PlainEmail(string Value);

public class Bug6332Guest
{
    public Guid Id { get; set; }
    public Bug6332BareEmail Email { get; set; }
    public Bug6332BareEmail? PreviousEmail { get; set; }
    public Bug6332BareRoom Room { get; set; }
    public Bug6332PlainEmail Contact { get; set; }
}

public class Bug6332Roster
{
    public Guid Id { get; set; }
    public List<Bug6332Guest> Guests { get; set; } = new();
}

/// <summary>
/// #6332. A strong-typed value Marten has not been told about is a child document to LINQ, and comparing one used to
/// throw a <see cref="BadLinqExpressionException" /> advising <c>x.Email.Value</c>, which silently matches nothing
/// when a JsonConverter writes the bare value. Equality now compares the stored JSON with the value as the store
/// serializes it, so it is right whether the value is stored bare or as an object.
/// </summary>
public partial class where_clause_custom_store_regressions: OneOffConfigurationsContext
{
    private readonly Bug6332Guest _alice = new()
    {
        Id = Guid.NewGuid(),
        Email = new("alice@example.com"),
        PreviousEmail = new("alice@old.example.com"),
        Room = new(265),
        Contact = new("alice@contact.example.com")
    };

    private readonly Bug6332Guest _bob = new()
    {
        Id = Guid.NewGuid(),
        Email = new("bob@example.com"),
        PreviousEmail = null,
        Room = new(101),
        Contact = new("bob@contact.example.com")
    };

    private async Task storeGuestsAsync(Action<StoreOptions> configure)
    {
        StoreOptions(configure);
        theSession.Store(_alice, _bob);
        await theSession.SaveChangesAsync();
    }

    private static void systemTextJson(StoreOptions opts) => opts.UseSystemTextJsonForSerialization();

    private static void newtonsoft(StoreOptions opts) => opts.UseNewtonsoftForSerialization();

    public static IEnumerable<object[]> Serializers()
    {
        yield return [new Action<StoreOptions>(systemTextJson)];
        yield return [new Action<StoreOptions>(newtonsoft)];
    }

    [Theory(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.equality_on_a_value_its_converter_writes_bare")]
    [MemberData(nameof(Serializers))]
    public async Task equality_on_a_value_its_converter_writes_bare(Action<StoreOptions> serializer)
    {
        await storeGuestsAsync(serializer);

        // The premise: the stored JSON holds the bare string, with no Value member to query
        var json = await theSession.Json.FindByIdAsync<Bug6332Guest>(_alice.Id);
        json.ShouldContain("\"alice@example.com\"");
        json.ShouldNotContain("\"Value\":\"alice@example.com\"");

        var email = new Bug6332BareEmail("alice@example.com");
        var found = await theSession.Query<Bug6332Guest>().Where(x => x.Email == email).ToListAsync();

        found.Select(x => x.Id).ShouldBe([_alice.Id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.equality_on_a_member_of_another_object")]
    public async Task equality_on_a_member_of_another_object()
    {
        // The rehearsal's shape: x.Email == left.Email
        await storeGuestsAsync(systemTextJson);

        var left = new Bug6332Guest { Email = new("bob@example.com") };
        var found = await theSession.Query<Bug6332Guest>().Where(x => x.Email == left.Email).ToListAsync();

        found.Select(x => x.Id).ShouldBe([_bob.Id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.inequality_on_a_value_its_converter_writes_bare")]
    public async Task inequality_on_a_value_its_converter_writes_bare()
    {
        await storeGuestsAsync(systemTextJson);

        var email = new Bug6332BareEmail("alice@example.com");
        var found = await theSession.Query<Bug6332Guest>().Where(x => x.Email != email).ToListAsync();

        found.Select(x => x.Id).ShouldBe([_bob.Id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.equality_on_a_number_its_converter_writes_bare")]
    public async Task equality_on_a_number_its_converter_writes_bare()
    {
        await storeGuestsAsync(systemTextJson);

        var room = new Bug6332BareRoom(265);
        var found = await theSession.Query<Bug6332Guest>().Where(x => x.Room == room).ToListAsync();

        found.Select(x => x.Id).ShouldBe([_alice.Id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.equality_and_null_on_a_nullable_value")]
    public async Task equality_and_null_on_a_nullable_value()
    {
        await storeGuestsAsync(systemTextJson);

        var previous = new Bug6332BareEmail("alice@old.example.com");
        (await theSession.Query<Bug6332Guest>().Where(x => x.PreviousEmail == previous).ToListAsync())
            .Select(x => x.Id).ShouldBe([_alice.Id]);

        (await theSession.Query<Bug6332Guest>().Where(x => x.PreviousEmail == null).ToListAsync())
            .Select(x => x.Id).ShouldBe([_bob.Id]);
    }

    [Theory(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.equality_on_a_value_without_a_converter")]
    [MemberData(nameof(Serializers))]
    public async Task equality_on_a_value_without_a_converter(Action<StoreOptions> serializer)
    {
        await storeGuestsAsync(serializer);

        var contact = new Bug6332PlainEmail("bob@contact.example.com");

        // Stored as an object, so both the comparison and the inner member work
        (await theSession.Query<Bug6332Guest>().Where(x => x.Contact == contact).ToListAsync())
            .Select(x => x.Id).ShouldBe([_bob.Id]);

        (await theSession.Query<Bug6332Guest>().Where(x => x.Contact.Value == contact.Value).ToListAsync())
            .Select(x => x.Id).ShouldBe([_bob.Id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.equality_inside_a_child_collection")]
    public async Task equality_inside_a_child_collection()
    {
        StoreOptions(systemTextJson);

        var roster = new Bug6332Roster { Id = Guid.NewGuid(), Guests = [_alice, _bob] };
        var other = new Bug6332Roster { Id = Guid.NewGuid(), Guests = [] };
        theSession.Store(roster, other);
        await theSession.SaveChangesAsync();

        var email = new Bug6332BareEmail("bob@example.com");
        var found = await theSession.Query<Bug6332Roster>()
            .Where(x => x.Guests.Any(g => g.Email == email))
            .ToListAsync();

        found.Select(x => x.Id).ShouldBe([roster.Id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.a_registered_value_type_still_queries_as_its_value")]
    public async Task a_registered_value_type_still_queries_as_its_value()
    {
        // Its own type: RegisterValueType also teaches the process-wide PostgresqlProvider the type's column type,
        // which would change how every other store in this test process treats Bug6332BareEmail
        StoreOptions(opts =>
        {
            opts.UseSystemTextJsonForSerialization();
            opts.RegisterValueType(typeof(Bug6332RegisteredEmail));
        });

        var alice = new Bug6332Subscriber { Id = Guid.NewGuid(), Email = new("alice@example.com") };
        var bob = new Bug6332Subscriber { Id = Guid.NewGuid(), Email = new("bob@example.com") };
        theSession.Store(alice, bob);
        await theSession.SaveChangesAsync();

        var json = await theSession.Json.FindByIdAsync<Bug6332Subscriber>(alice.Id);
        json.ShouldNotContain("\"Value\"");

        var email = new Bug6332RegisteredEmail("alice@example.com");
        (await theSession.Query<Bug6332Subscriber>().Where(x => x.Email == email).ToListAsync())
            .Select(x => x.Id).ShouldBe([alice.Id]);

        // Registered, it orders as the bare value too
        (await theSession.Query<Bug6332Subscriber>().OrderBy(x => x.Email).ToListAsync())
            .Select(x => x.Id).ShouldBe([alice.Id, bob.Id]);
    }

    [Fact(DisplayName = "LinqTests.Bugs.Bug_6332_strong_typed_value_equality.an_ordering_comparison_on_a_bare_value_advises_registering_it_and_not_the_inner_member")]
    public async Task an_ordering_comparison_on_a_bare_value_advises_registering_it_and_not_the_inner_member()
    {
        await storeGuestsAsync(systemTextJson);

        var email = new Bug6332BareEmail("alice@example.com");
        var ex = await Should.ThrowAsync<BadLinqExpressionException>(async () =>
            await theSession.Query<Bug6332Guest>()
                .Where(x => x.Email > email)
                .ToListAsync());

        ex.Message.ShouldContain("opts.RegisterValueType(typeof(Bug6332BareEmail))");
        ex.Message.ShouldNotContain("x.Email.Value");
    }
}
