using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace Marten.Testing;

public enum PermutationColor
{
    Red,
    Green,
    Blue
}

public class PermutationDoc
{
    public Guid Id { get; set; }
    public PermutationColor Color { get; set; }
}

public record PermutationStarted(PermutationColor Color);

/// <summary>
/// The four pre-built IntegrationContext stores of #6364: each one is a store of its own, in its own schema, with
/// its own stream identity and enum storage, and on the harness default serializer.
/// </summary>
public class pre_built_store_permutations: IntegrationContext
{
    public pre_built_store_permutations(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(PermutationDoc)];

    [Fact]
    public void the_default_permutation_is_the_public_store()
    {
        theStore.Options.DatabaseSchemaName.ShouldBe("public");
        theStore.Options.Events.StreamIdentity.ShouldBe(StreamIdentity.AsGuid);
        theStore.Options.EnumStorage.ShouldBe(EnumStorage.AsInteger);
    }

    [Theory]
    [StorePermutations]
    public async Task each_permutation_has_its_own_schema_and_settings(StorePermutation permutation)
    {
        await UsePermutation(permutation);

        theStore.Options.DatabaseSchemaName.ShouldBe(DefaultStoreFixture.SchemaFor(permutation));
        theStore.Options.Events.StreamIdentity.ShouldBe(permutation.StreamIdentity());
        theStore.Options.EnumStorage.ShouldBe(permutation.EnumStorage());

        // Only the enum storage differs: the serializer stays the harness default, which follows
        // DEFAULT_SERIALIZER in this project
        theStore.Options.Serializer().GetType().ShouldBe(new StoreOptions().Serializer().GetType());
    }

    [Theory]
    [StorePermutations]
    public async Task enums_are_stored_as_the_permutation_says(StorePermutation permutation)
    {
        await UsePermutation(permutation);

        var doc = new PermutationDoc { Id = Guid.NewGuid(), Color = PermutationColor.Green };
        theSession.Store(doc);
        await theSession.SaveChangesAsync();

        var json = await theSession.Json.FindByIdAsync<PermutationDoc>(doc.Id);
        if (permutation.EnumStorage() == EnumStorage.AsString)
        {
            json.ShouldContain("\"Green\"");
        }
        else
        {
            json.ShouldNotContain("Green");
        }

        (await theSession.Query<PermutationDoc>().SingleAsync(x => x.Color == PermutationColor.Green))
            .Id.ShouldBe(doc.Id);
    }

    [Theory]
    [StorePermutations]
    public async Task streams_use_the_permutations_identity(StorePermutation permutation)
    {
        await UsePermutation(permutation);

        if (permutation.StreamIdentity() == StreamIdentity.AsString)
        {
            var key = $"permutation-{Guid.NewGuid():N}";
            theSession.Events.StartStream(key, new PermutationStarted(PermutationColor.Blue));
            await theSession.SaveChangesAsync();

            var events = await theSession.Events.FetchStreamAsync(key);
            events.Single().Data.ShouldBe(new PermutationStarted(PermutationColor.Blue));
        }
        else
        {
            var id = Guid.NewGuid();
            theSession.Events.StartStream(id, new PermutationStarted(PermutationColor.Blue));
            await theSession.SaveChangesAsync();

            var events = await theSession.Events.FetchStreamAsync(id);
            events.Single().Data.ShouldBe(new PermutationStarted(PermutationColor.Blue));
        }
    }

    [Fact]
    public async Task use_permutation_clears_the_newly_selected_store()
    {
        await UsePermutation(StorePermutation.GuidStreamStringEnum);
        theSession.Store(new PermutationDoc { Id = Guid.NewGuid(), Color = PermutationColor.Red });
        await theSession.SaveChangesAsync();
        (await theSession.Query<PermutationDoc>().CountAsync()).ShouldBe(1);

        // Selecting it again runs ClearedBeforeEachTest against it, not against the class's default store
        await UsePermutation(StorePermutation.GuidStreamStringEnum);
        (await theSession.Query<PermutationDoc>().CountAsync()).ShouldBe(0);
    }

    [Theory]
    [StorePermutations(StorePermutationAxis.StreamIdentity)]
    public async Task the_stream_identity_axis_keeps_integer_enums(StorePermutation permutation)
    {
        await UsePermutation(permutation);
        theStore.Options.EnumStorage.ShouldBe(EnumStorage.AsInteger);
    }

    [Theory]
    [StorePermutations(StorePermutationAxis.EnumStorage)]
    public async Task the_enum_storage_axis_keeps_guid_streams(StorePermutation permutation)
    {
        await UsePermutation(permutation);
        theStore.Options.Events.StreamIdentity.ShouldBe(StreamIdentity.AsGuid);
    }
}

/// <summary>
/// A class-level <see cref="IntegrationContext.Permutation"/> selects the store before
/// <see cref="IntegrationContext.ClearedBeforeEachTest"/> runs, so the clear hits the store the tests use.
/// </summary>
public class class_level_store_permutation: IntegrationContext
{
    public class_level_store_permutation(DefaultStoreFixture fixture): base(fixture)
    {
    }

    protected override StorePermutation Permutation => StorePermutation.StringStreamStringEnum;

    protected override IEnumerable<Type> ClearedBeforeEachTest => [typeof(PermutationDoc)];

    [Fact]
    public async Task uses_the_class_permutation_and_clears_it_first()
    {
        theStore.Options.DatabaseSchemaName.ShouldBe("string_events_enum_strings");
        theStore.Options.Events.StreamIdentity.ShouldBe(StreamIdentity.AsString);
        theStore.Options.EnumStorage.ShouldBe(EnumStorage.AsString);

        (await theSession.Query<PermutationDoc>().CountAsync()).ShouldBe(0);

        theSession.Store(new PermutationDoc { Id = Guid.NewGuid(), Color = PermutationColor.Red });
        await theSession.SaveChangesAsync();
    }

    [Fact]
    public async Task starts_empty_again()
    {
        (await theSession.Query<PermutationDoc>().CountAsync()).ShouldBe(0);

        theSession.Store(new PermutationDoc { Id = Guid.NewGuid(), Color = PermutationColor.Blue });
        await theSession.SaveChangesAsync();
    }
}
