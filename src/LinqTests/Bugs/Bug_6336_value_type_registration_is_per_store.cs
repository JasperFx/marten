#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using StjConverter = System.Text.Json.Serialization.JsonConverterAttribute;

namespace LinqTests.Bugs;

// Two strong-typed values whose converters write the bare string, so a document stores {"Work": "a@b.com"}.
// Each is registered by exactly one of the stores below, and by no other test, so nothing else in the process
// can have put either into PostgresqlProvider.Instance.
[StjConverter(typeof(Bug6336WorkEmailConverter))]
public readonly record struct Bug6336WorkEmail(string Value);

public class Bug6336WorkEmailConverter: System.Text.Json.Serialization.JsonConverter<Bug6336WorkEmail>
{
    public override Bug6336WorkEmail Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, Bug6336WorkEmail value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

[StjConverter(typeof(Bug6336HomeEmailConverter))]
public readonly record struct Bug6336HomeEmail(string Value);

public class Bug6336HomeEmailConverter: System.Text.Json.Serialization.JsonConverter<Bug6336HomeEmail>
{
    public override Bug6336HomeEmail Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, Bug6336HomeEmail value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

public class Bug6336Contact
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Bug6336WorkEmail Work { get; set; }
    public Bug6336HomeEmail Home { get; set; }
}

/// <summary>
///     #6336. <c>RegisterValueType</c> wrote the type's column mapping into the process-wide
///     <c>PostgresqlProvider.Instance</c>, so after one store registered a value type every other store in the
///     process treated it as a mapped scalar, even a store that never registered it. Each store now sees only the
///     value types it registered itself.
/// </summary>
public class Bug_6336_value_type_registration_is_per_store: IAsyncLifetime
{
    private DocumentStore _workStore = null!;
    private DocumentStore _homeStore = null!;
    private DocumentStore _neitherStore = null!;

    private readonly Bug6336Contact _alice = new()
    {
        Id = Guid.NewGuid(),
        Name = "alice",
        Work = new("alice@work.example.com"),
        Home = new("alice@home.example.com")
    };

    private readonly Bug6336Contact _bob = new()
    {
        Id = Guid.NewGuid(),
        Name = "bob",
        Work = new("bob@work.example.com"),
        Home = new("bob@home.example.com")
    };

    private static DocumentStore open(string schema, Action<StoreOptions> configure)
    {
        return DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.UseSystemTextJsonForSerialization();
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            configure(opts);
        });
    }

    public async ValueTask InitializeAsync()
    {
        // All three are configured before anything is queried, so each store's registration is already in the
        // process when the others parse their LINQ
        _workStore = open("bug6336_work", opts => opts.RegisterValueType(typeof(Bug6336WorkEmail)));
        _homeStore = open("bug6336_home", opts => opts.RegisterValueType(typeof(Bug6336HomeEmail)));
        _neitherStore = open("bug6336_neither", _ => { });

        foreach (var store in new[] { _workStore, _homeStore, _neitherStore })
        {
            await store.Advanced.Clean.DeleteAllDocumentsAsync();
            await using var session = store.LightweightSession();
            session.Store(_alice, _bob);
            await session.SaveChangesAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _workStore.DisposeAsync();
        await _homeStore.DisposeAsync();
        await _neitherStore.DisposeAsync();
    }

    [Fact]
    public void each_store_sees_only_the_mappings_it_registered()
    {
        _workStore.Options.HasTypeMapping(typeof(Bug6336WorkEmail)).ShouldBeTrue();
        _workStore.Options.HasTypeMapping(typeof(Bug6336HomeEmail)).ShouldBeFalse();

        _homeStore.Options.HasTypeMapping(typeof(Bug6336HomeEmail)).ShouldBeTrue();
        _homeStore.Options.HasTypeMapping(typeof(Bug6336WorkEmail)).ShouldBeFalse();

        _neitherStore.Options.HasTypeMapping(typeof(Bug6336WorkEmail)).ShouldBeFalse();
        _neitherStore.Options.HasTypeMapping(typeof(Bug6336HomeEmail)).ShouldBeFalse();
        _neitherStore.Options.HasTypeMapping(typeof(Bug6336WorkEmail?)).ShouldBeFalse();

        _neitherStore.Options.GetDatabaseType(typeof(Bug6336WorkEmail), Weasel.Core.EnumStorage.AsInteger)
            .ShouldBe("jsonb");
        _workStore.Options.GetDatabaseType(typeof(Bug6336WorkEmail), Weasel.Core.EnumStorage.AsInteger)
            .ShouldNotBe("jsonb");
    }

    [Fact]
    public void a_value_type_another_store_registered_is_a_json_comparison_here()
    {
        // Registered here: queried as its inner value
        using var work = _workStore.QuerySession();
        work.Query<Bug6336Contact>().Where(x => x.Work == _alice.Work).ToCommand().CommandText
            .ShouldNotContain("-> 'Work' =");

        // Registered by the other store only: compared as JSON, as in a process where no store registered it
        work.Query<Bug6336Contact>().Where(x => x.Home == _alice.Home).ToCommand().CommandText
            .ShouldContain("-> 'Home' =");

        using var home = _homeStore.QuerySession();
        home.Query<Bug6336Contact>().Where(x => x.Work == _alice.Work).ToCommand().CommandText
            .ShouldContain("-> 'Work' =");
    }

    [Fact]
    public async Task every_store_finds_the_document_by_either_value()
    {
        foreach (var store in new[] { _workStore, _homeStore, _neitherStore })
        {
            await using var session = store.QuerySession();

            var byWork = await session.Query<Bug6336Contact>().Where(x => x.Work == _alice.Work).ToListAsync();
            byWork.Select(x => x.Name).ShouldBe(["alice"]);

            var byHome = await session.Query<Bug6336Contact>().Where(x => x.Home == _bob.Home).ToListAsync();
            byHome.Select(x => x.Name).ShouldBe(["bob"]);

            var notBob = await session.Query<Bug6336Contact>().Where(x => x.Home != _bob.Home).ToListAsync();
            notBob.Select(x => x.Name).ShouldBe(["alice"]);
        }
    }

    [Fact]
    public async Task a_registered_value_type_still_orders_as_its_value_in_its_own_store()
    {
        await using var session = _workStore.QuerySession();

        var names = await session.Query<Bug6336Contact>().OrderByDescending(x => x.Work).Select(x => x.Name)
            .ToListAsync();

        names.ShouldBe(["bob", "alice"]);
    }
}
