#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Newtonsoft;
using Marten.Services.Json;
using Marten.Testing.Harness;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace LinqTests.Unions;

public class Bug6328Invoice
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public UnionPayment Payment { get; set; }
    public UnionPayment? Maybe { get; set; }
    public UnionCode Code { get; set; }
    public UnionNumber Number { get; set; }
    public List<UnionPayment> History { get; set; } = new();
}

/// <summary>
///     #6328, reported by @robertodalmonte. With the Newtonsoft serializer a C# union member was written, read back
///     as the default union, and erased by the next save, with no error at any step. Json.NET saw the union as a
///     struct with one get-only property. Marten.Newtonsoft now reads and writes unions with a converter.
/// </summary>
public class Bug_6328_newtonsoft_union_round_trip: OneOffConfigurationsContext
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void useNewtonsoft(Action<JsonSerializerSettings>? configure = null)
    {
        StoreOptions(opts =>
        {
            opts.UseNewtonsoftForSerialization(configure: configure);
            opts.Schema.For<Bug6328Invoice>();
        });
    }

    private Bug6328Invoice invoice() => new()
    {
        Id = Guid.NewGuid(),
        Name = "first",
        Payment = new UnionPayment(new UnionCard("1234")),
        Maybe = new UnionPayment(new UnionCash(12.5m)),
        Code = new UnionCode("abc"),
        Number = new UnionNumber(3),
        History = [new UnionPayment(new UnionCash(1m)), new UnionPayment(new UnionCard("9999"))]
    };

    private static void shouldMatch(Bug6328Invoice loaded)
    {
        loaded.Payment.Value.ShouldBe(new UnionCard("1234"));
        loaded.Maybe!.Value.Value.ShouldBe(new UnionCash(12.5m));
        loaded.Code.Value.ShouldBe("abc");

        // int and double are both JSON numbers, so the case's type is what tells them apart
        loaded.Number.Value.ShouldBeOfType<int>().ShouldBe(3);
        loaded.History.Select(x => x.Value).ShouldBe([new UnionCash(1m), new UnionCard("9999")]);
    }

    [Fact]
    public async Task a_union_member_round_trips_and_survives_the_next_save()
    {
        useNewtonsoft();
        var stored = invoice();

        await using (var session = theStore.LightweightSession())
        {
            session.Store(stored);
            await session.SaveChangesAsync(Ct);
        }

        await using (var session = theStore.LightweightSession())
        {
            var loaded = (await session.LoadAsync<Bug6328Invoice>(stored.Id, Ct))!;
            shouldMatch(loaded);

            // The save that used to store the default union over the real case
            loaded.Name = "renamed";
            session.Store(loaded);
            await session.SaveChangesAsync(Ct);
        }

        await using var query = theStore.QuerySession();
        var reloaded = (await query.LoadAsync<Bug6328Invoice>(stored.Id, Ct))!;
        reloaded.Name.ShouldBe("renamed");
        shouldMatch(reloaded);
    }

    [Fact]
    public async Task the_default_union_round_trips()
    {
        useNewtonsoft();
        var stored = new Bug6328Invoice { Id = Guid.NewGuid(), Name = "unpaid" };

        await using (var session = theStore.LightweightSession())
        {
            session.Store(stored);
            await session.SaveChangesAsync(Ct);
        }

        await using var query = theStore.QuerySession();
        var loaded = (await query.LoadAsync<Bug6328Invoice>(stored.Id, Ct))!;
        loaded.Payment.Value.ShouldBeNull();
        loaded.Maybe.ShouldBeNull();
    }

    [Fact]
    public async Task round_trips_with_camel_casing_and_no_type_name_handling()
    {
        useNewtonsoft(settings =>
        {
            settings.TypeNameHandling = TypeNameHandling.None;
            settings.ContractResolver = new CamelCasePropertyNamesContractResolver();
        });
        var stored = invoice();

        await using (var session = theStore.LightweightSession())
        {
            session.Store(stored);
            await session.SaveChangesAsync(Ct);
        }

        await using var query = theStore.QuerySession();
        shouldMatch((await query.LoadAsync<Bug6328Invoice>(stored.Id, Ct))!);
    }

    [Fact]
    public void a_row_written_before_the_converter_existed_reads_back()
    {
        // What Marten.Newtonsoft 10.3 wrote for Payment = Card("1234"): Json.NET's own $type under
        // TypeNameHandling.Auto, inside the union's Value property
        var assembly = typeof(UnionCard).Assembly.GetName().Name;
        var json = $$$"""{"Id": "{{{Guid.NewGuid()}}}", "Name": "old", "Payment": {"Value": {"$type": "{{{typeof(UnionCard).FullName}}}, {{{assembly}}}", "Last4": "1234"}}, "Code": {"Value": "abc"}}""";

        var serializer = new Marten.Services.JsonNetSerializer();
        var loaded = serializer.FromJson<Bug6328Invoice>(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)));

        loaded.Payment.Value.ShouldBe(new UnionCard("1234"));
        loaded.Code.Value.ShouldBe("abc");
    }

    [Fact]
    public void an_untyped_object_case_that_could_be_either_case_is_refused_rather_than_read_as_the_default()
    {
        // Two object cases and no $type: reading it as the default union is what used to erase it on the next save
        var json = """{"Payment": {"Value": {"Last4": "1234"}}}""";

        var serializer = new Marten.Services.JsonNetSerializer();
        Should.Throw<JsonSerializationException>(() =>
            serializer.FromJson<Bug6328Invoice>(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))));
    }

    [Fact]
    public void a_type_that_is_not_a_case_is_refused()
    {
        var json = """{"Payment": {"Value": {"$type": "System.Uri, System.Private.Uri", "Last4": "1234"}}}""";

        var serializer = new Marten.Services.JsonNetSerializer();
        Should.Throw<JsonSerializationException>(() =>
            serializer.FromJson<Bug6328Invoice>(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))))
            .Message.ShouldContain("not one of its cases");
    }
}
