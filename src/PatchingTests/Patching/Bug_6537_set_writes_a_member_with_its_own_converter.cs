#nullable enable
using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using Marten;
using Marten.Newtonsoft;
using Marten.Patching;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using NewtonsoftConverter = Newtonsoft.Json.JsonConverterAttribute;
using StjConverter = System.Text.Json.Serialization.JsonConverterAttribute;

namespace PatchingTests.Patching;

/// <summary>
///     #6537: <c>Set()</c> stores a different value than <c>Store()</c> for a member with a converter. It writes the
///     value as it writes any value, so the converter declared on the member is left out, and loading the document can
///     then fail. With <see cref="AdvancedOptions.PatchSetUsesMemberConverters" /> both serializers write the value with
///     the member's converter. Off by default, so <c>Set()</c> writes as it always has.
/// </summary>
public class Bug_6537_set_writes_a_member_with_its_own_converter: OneOffConfigurationsContext
{
    public record Money(decimal Amount, string Currency);

    public class Customer
    {
        [StjConverter(typeof(MoneyAsTextStj))]
        [NewtonsoftConverter(typeof(MoneyAsTextNewtonsoft))]
        public Money? Credit { get; set; }
    }

    public class Order
    {
        public Guid Id { get; set; }

        [StjConverter(typeof(MoneyAsTextStj))]
        [NewtonsoftConverter(typeof(MoneyAsTextNewtonsoft))]
        public Money? Total { get; set; }

        // The same type without a converter of its own, written as an object as before
        public Money? Discount { get; set; }

        public Customer Customer { get; set; } = new();
    }

    private void useSerializer(string serializer, bool memberConverters = true)
        => StoreOptions(opts =>
        {
            opts.Advanced.PatchSetUsesMemberConverters = memberConverters;

            if (serializer == "newtonsoft")
            {
                opts.UseNewtonsoftForSerialization();
            }
            else
            {
                opts.UseSystemTextJsonForSerialization();
            }
        });

    private static readonly Money Before = new(1m, "EUR");
    private static readonly Money After = new(12.5m, "EUR");

    private async Task<Guid> storeAsync(Order order)
    {
        await using var session = theStore.LightweightSession();
        session.Store(order);
        await session.SaveChangesAsync();
        return order.Id;
    }

    private async Task<JsonElement> storedJsonAsync(Guid id)
    {
        await using var query = theStore.QuerySession();
        var json = await query.Json.FindByIdAsync<Order>(id);
        json.ShouldNotBeNull();
        return JsonDocument.Parse(json!).RootElement.Clone();
    }

    // Stores one order with the new values, and patches another one to the same values. Returns both as stored.
    private async Task<(JsonElement Stored, JsonElement Patched, Guid PatchedId)> storeAndPatchAsync()
    {
        // What storing the whole document writes
        var stored = await storeAsync(new Order
        {
            Id = Guid.NewGuid(), Total = After, Discount = After, Customer = new Customer { Credit = After }
        });

        var patched = await storeAsync(new Order
        {
            Id = Guid.NewGuid(), Total = Before, Discount = Before, Customer = new Customer { Credit = Before }
        });

        await using (var session = theStore.LightweightSession())
        {
            session.Patch<Order>(patched)
                .Set(x => x.Total, After)
                .Set(x => x.Discount, After)
                .Set(x => x.Customer.Credit, After);
            await session.SaveChangesAsync();
        }

        return (await storedJsonAsync(stored), await storedJsonAsync(patched), patched);
    }

    [Theory]
    [InlineData("system-text-json")]
    [InlineData("newtonsoft")]
    public async Task by_default_set_writes_the_value_without_the_member_converter(string serializer)
    {
        useSerializer(serializer, memberConverters: false);

        var (expected, actual, _) = await storeAndPatchAsync();

        // As before 10.8: the value as the serializer writes any Money, not as the member's converter writes it
        expected.GetProperty("Total").GetString().ShouldBe("12.5 EUR");
        var total = actual.GetProperty("Total");
        total.ValueKind.ShouldBe(JsonValueKind.Object);
        total.GetProperty("Amount").GetDecimal().ShouldBe(12.5m);
        total.GetProperty("Currency").GetString().ShouldBe("EUR");
        actual.GetProperty("Customer").GetProperty("Credit").ValueKind.ShouldBe(JsonValueKind.Object);

        // A member without a converter of its own is the same either way
        JsonElement.DeepEquals(actual.GetProperty("Discount"), expected.GetProperty("Discount")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("system-text-json")]
    [InlineData("newtonsoft")]
    public async Task with_member_converters_set_stores_the_same_value_as_store(string serializer)
    {
        useSerializer(serializer);

        var (expected, actual, patched) = await storeAndPatchAsync();

        actual.GetProperty("Total").GetString().ShouldBe("12.5 EUR");
        JsonElement.DeepEquals(actual.GetProperty("Total"), expected.GetProperty("Total")).ShouldBeTrue();
        JsonElement.DeepEquals(actual.GetProperty("Discount"), expected.GetProperty("Discount")).ShouldBeTrue();
        JsonElement.DeepEquals(actual.GetProperty("Customer").GetProperty("Credit"),
            expected.GetProperty("Customer").GetProperty("Credit")).ShouldBeTrue();

        // And it loads back
        await using var query = theStore.QuerySession();
        var order = await query.LoadAsync<Order>(patched);
        order.ShouldNotBeNull();
        order.Total.ShouldBe(After);
        order.Discount.ShouldBe(After);
        order.Customer.Credit.ShouldBe(After);
    }

    [Theory]
    [InlineData("system-text-json", true)]
    [InlineData("newtonsoft", true)]
    [InlineData("system-text-json", false)]
    [InlineData("newtonsoft", false)]
    public async Task set_to_null_stores_null(string serializer, bool memberConverters)
    {
        useSerializer(serializer, memberConverters);

        var id = await storeAsync(new Order { Id = Guid.NewGuid(), Total = Before });

        await using (var session = theStore.LightweightSession())
        {
            session.Patch<Order>(id).Set(x => x.Total, null);
            await session.SaveChangesAsync();
        }

        (await storedJsonAsync(id)).GetProperty("Total").ValueKind.ShouldBe(JsonValueKind.Null);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Order>(id))!.Total.ShouldBeNull();
    }

    private static string format(Money money)
        => $"{money.Amount.ToString(CultureInfo.InvariantCulture)} {money.Currency}";

    private static Money parse(string text)
    {
        var parts = text.Split(' ');
        return new Money(decimal.Parse(parts[0], CultureInfo.InvariantCulture), parts[1]);
    }

    public class MoneyAsTextStj: System.Text.Json.Serialization.JsonConverter<Money>
    {
        public override Money? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => parse(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, Money value, JsonSerializerOptions options)
            => writer.WriteStringValue(format(value));
    }

    public class MoneyAsTextNewtonsoft: Newtonsoft.Json.JsonConverter<Money>
    {
        public override void WriteJson(Newtonsoft.Json.JsonWriter writer, Money? value,
            Newtonsoft.Json.JsonSerializer serializer)
            => writer.WriteValue(format(value!));

        public override Money? ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, Money? existingValue,
            bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer)
            => reader.Value is string text ? parse(text) : null;
    }
}
