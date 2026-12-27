#nullable enable
using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Newtonsoft;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace LinqTests.Unions;

/// <summary>
///     #5735: LINQ over a C# union-typed document member: which case it holds (a type test), a member of the
///     case, a primitive case read as itself, and the default union. The type test is rendered by Weasel's
///     shared <c>PostgresqlUnionSqlDialect</c> (weasel#744).
/// </summary>
/// <remarks>
///     The union pattern <c>x.Payment is UnionCard</c> does not compile in an expression tree (CS8122), so every
///     query here reaches the case through <c>IUnion.Value</c>, which is what users can write.
/// </remarks>
public class union_member_linq_tests: OneOffConfigurationsContext
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static UnionOrder order(string name, UnionPayment payment, UnionCode code = default,
        UnionPayment? maybe = null, UnionPayment? held = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Payment = payment,
        Code = code,
        Maybe = maybe,
        Holder = held == null ? null : new UnionHolder { Payment = held.Value }
    };

    private async Task<IQuerySession> seededAsync(Casing casing = Casing.Default)
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization(EnumStorage.AsInteger, casing));
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(UnionOrder));

        await using var session = theStore.LightweightSession();
        session.Store(
            order("card-1234", new UnionPayment(new UnionCard("1234")), new UnionCode(5),
                maybe: new UnionPayment(new UnionCard("9999")), held: new UnionPayment(new UnionCash(1m))),
            order("card-5678", new UnionPayment(new UnionCard("5678")), new UnionCode("abc")),
            order("cash-10", new UnionPayment(new UnionCash(10m)), new UnionCode(2),
                held: new UnionPayment(new UnionCard("4444"))),
            order("cash-250", new UnionPayment(new UnionCash(250m)), new UnionCode("5")),
            order("none", default, default));
        await session.SaveChangesAsync(Ct);

        return theStore.QuerySession();
    }

    private static async Task<string[]> names(IQueryable<UnionOrder> query)
        => (await query.Select(x => x.Name).ToListAsync(Ct)).Order().ToArray();

    // jasperfx#1529: the Default-casing row is a LinqWhereCompliance fact; the camel-cased JSON is Marten's own
    [Theory]
    [InlineData(Casing.CamelCase)]
    public async Task type_test_on_an_object_case(Casing casing)
    {
        await using var query = await seededAsync(casing);
        var docs = query.Query<UnionOrder>();

        (await names(docs.Where(x => x.Payment.Value is UnionCard))).ShouldBe(["card-1234", "card-5678"]);
        (await names(docs.Where(x => x.Payment.Value is UnionCash))).ShouldBe(["cash-10", "cash-250"]);
        (await names(docs.Where(x => !(x.Payment.Value is UnionCard))))
            .ShouldBe(["cash-10", "cash-250", "none"]);
        (await names(docs.Where(x => x.Payment.Value is UnionCard || x.Payment.Value is UnionCash)))
            .ShouldBe(["card-1234", "card-5678", "cash-10", "cash-250"]);
    }

    // jasperfx#1529: the Default-casing row is a LinqWhereCompliance fact; the camel-cased JSON is Marten's own
    [Theory]
    [InlineData(Casing.CamelCase)]
    public async Task a_member_of_a_case(Casing casing)
    {
        await using var query = await seededAsync(casing);
        var docs = query.Query<UnionOrder>();

        (await names(docs.Where(x => ((UnionCard)x.Payment.Value!).Last4 == "5678"))).ShouldBe(["card-5678"]);
        (await names(docs.Where(x => (x.Payment.Value as UnionCash)!.Amount > 50m))).ShouldBe(["cash-250"]);
        (await names(docs.Where(x => x.Payment.Value is UnionCash && ((UnionCash)x.Payment.Value).Amount < 50m)))
            .ShouldBe(["cash-10"]);
        (await names(docs.Where(x => ((UnionCard)x.Payment.Value!).Last4.StartsWith("12"))))
            .ShouldBe(["card-1234"]);
    }

    [Fact]
    public async Task a_cast_compared_to_null_is_a_type_test()
    {
        await using var query = await seededAsync();
        var docs = query.Query<UnionOrder>();

        (await names(docs.Where(x => (x.Payment.Value as UnionCard) != null))).ShouldBe(["card-1234", "card-5678"]);
        (await names(docs.Where(x => (x.Payment.Value as UnionCard) == null)))
            .ShouldBe(["cash-10", "cash-250", "none"]);
    }

    private static async Task refused(Func<Task> query, params string[] fragments)
    {
        var message = (await Should.ThrowAsync<BadLinqExpressionException>(query)).Message;
        foreach (var fragment in fragments) message.ShouldContain(fragment);
    }

    [Fact]
    public async Task refusals()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization());
        await using var query = theStore.QuerySession();
        var docs = query.Query<UnionOrder>();
        var others = query.Query<UnionRefusalDoc>();

        // jasperfx#1529: the type test for a type no case is, the type test between two primitive cases of one JSON
        // kind, the union compared to a value and ordering by the whole union are LinqWhereCompliance facts now.
        // What stays: Marten's wording, and the refusals only Marten makes or words differently.

        // A cast to a type no case is.
        await refused(() => docs.Where(x => ((UnionDeposited)x.Payment.Value!).Amount > 1m).ToListAsync(Ct),
            "is not a case of UnionPayment");

        // Identical shapes, and a case that can be written like another.
        await refused(() => others.Where(x => x.Length.Value is UnionMeters).ToListAsync(Ct),
            "can look exactly like", "UnionFeet");
        await refused(() => others.Where(x => ((UnionFeet)x.Length.Value!).Value > 1).ToListAsync(Ct),
            "can look exactly like");

        // A nested union case.
        await refused(() => others.Where(x => x.Nested.Value is UnionPayment).ToListAsync(Ct), "itself a union");

        // The union's value sorted, and the union grouped by.
        await refused(() => docs.OrderBy(x => x.Payment.Value).ToListAsync(Ct), "no one value SQL can sort");
        await refused(() => docs.GroupBy(x => x.Payment).Select(g => g.Count()).ToListAsync(Ct), "GroupBy() key");

        // A member read off Value with no cast naming the case.
        await refused(() => docs.Where(x => x.Payment.Value!.GetHashCode() == 1).ToListAsync(Ct));
    }

    [Fact]
    public async Task the_case_shapes_come_from_the_serializer_options()
    {
        // Marten's System.Text.Json serializer writes a null property by default, so UnionTagged always
        // writes Note and is told apart from UnionPlain, which writes nothing.
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization());
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(UnionRefusalDoc));

        var tagged = new UnionRefusalDoc { Id = Guid.NewGuid(), Tag = new UnionTagged(null) };
        var plain = new UnionRefusalDoc { Id = Guid.NewGuid(), Tag = new UnionPlain() };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(tagged, plain);
            await session.SaveChangesAsync(Ct);
        }

        await using (var query = theStore.QuerySession())
        {
            (await query.Query<UnionRefusalDoc>().Where(x => x.Tag.Value is UnionPlain).Select(x => x.Id)
                .ToListAsync(Ct)).ShouldBe([plain.Id]);
            (await query.Query<UnionRefusalDoc>().Where(x => x.Tag.Value is UnionTagged).Select(x => x.Id)
                .ToListAsync(Ct)).ShouldBe([tagged.Id]);
        }

        // Leaving nulls out, a UnionTagged with no Note is written exactly like a UnionPlain.
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization(
            configure: o => o.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull));
        await using var ignoring = theStore.QuerySession();
        await refused(() => ignoring.Query<UnionRefusalDoc>().Where(x => x.Tag.Value is UnionPlain).ToListAsync(Ct),
            "UnionTagged", "can look exactly like");
    }

    [Fact]
    public async Task a_union_inside_a_child_collection_predicate_is_refused()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization());
        await using var query = theStore.QuerySession();

        await refused(() => query.Query<UnionBasket>()
                .Where(x => x.Lines.Any(l => l.Payment.Value is UnionCard)).ToListAsync(Ct),
            "inside a child collection predicate");
        await refused(() => query.Query<UnionBasket>()
                .Where(x => x.Lines.Any(l => ((UnionCard)l.Payment.Value!).Last4 == "1234")).ToListAsync(Ct),
            "inside a child collection predicate");
    }

    [Fact]
    public async Task newtonsoft_is_refused_because_it_does_not_write_the_bare_case()
    {
        StoreOptions(opts => opts.UseNewtonsoftForSerialization());
        await using var query = theStore.QuerySession();

        await refused(() => query.Query<UnionOrder>().Where(x => x.Payment.Value is UnionCard).ToListAsync(Ct),
            "only System.Text.Json writes a C# union as its bare active case");
    }
}
