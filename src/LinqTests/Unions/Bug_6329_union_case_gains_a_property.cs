#nullable enable
using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace LinqTests.Unions
{
    public record Bug6329Cash(decimal Amount);
}

// Two versions of one application, reading and writing the same table. Version 2 adds Holder to Card.
namespace LinqTests.Unions.Bug6329V1
{
    public record Card(string Last4);

    [JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
    public union Payment(Card, Bug6329Cash);

    public class Invoice
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Payment Payment { get; set; }
    }
}

namespace LinqTests.Unions.Bug6329V2
{
    public record Card(string Last4, string Holder);

    [JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
    public union Payment(Card, Bug6329Cash);

    public class Invoice
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Payment Payment { get; set; }
    }

    // A case the absent properties cannot rule out: Withdrawn has everything Deposited has, so a Withdrawn is
    // told from a Deposited only by Reason. Reason stays required; Amount, which both write, does not.
    public record Deposited(decimal Amount);

    public record Withdrawn(decimal Amount, string Reason, string Teller);

    public union Entry(Deposited, Withdrawn);

    public class Ledger
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Entry Entry { get; set; }
    }
}

namespace LinqTests.Unions
{
    /// <summary>
    ///     #6329, reported by @robertodalmonte. A union case was recognised in SQL by requiring every property it
    ///     always writes. Adding a property to the case hid every row stored before the change from LINQ, with no
    ///     error, and moved them to the other side of a negated type test, while the same rows still loaded as
    ///     that case. A case now requires only the properties needed to tell it from another case.
    /// </summary>
    public class Bug_6329_union_case_gains_a_property: IAsyncLifetime
    {
        private const string Schema = "bug6329_union_evolution";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static DocumentStore open(bool version1 = false) => DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = Schema;
            opts.UseSystemTextJsonForSerialization(EnumStorage.AsInteger);
            opts.AutoCreateSchemaObjects = AutoCreate.All;

            // Each version of the application maps its own Invoice to the same table
            if (version1)
            {
                opts.Schema.For<Bug6329V1.Invoice>().DocumentAlias("bug6329_invoice");
            }
            else
            {
                opts.Schema.For<Bug6329V2.Invoice>().DocumentAlias("bug6329_invoice");
            }
        });

        public async ValueTask InitializeAsync()
        {
            // Version 1 writes Card(Last4)
            await using var v1 = open(version1: true);
            await v1.Advanced.Clean.CompletelyRemoveAllAsync(Ct);

            await using var session = v1.LightweightSession();
            session.Store(new Bug6329V1.Invoice { Id = Guid.NewGuid(), Name = "old card", Payment = new Bug6329V1.Card("1234") });
            session.Store(new Bug6329V1.Invoice { Id = Guid.NewGuid(), Name = "old cash", Payment = new Bug6329Cash(1m) });
            await session.SaveChangesAsync(Ct);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static async Task<string[]> names(IQueryable<Bug6329V2.Invoice> query)
            => (await query.Select(x => x.Name).ToListAsync(Ct)).Order().ToArray();

        [Fact]
        public async Task rows_stored_before_a_case_gained_a_property_are_still_that_case()
        {
            // Version 2 adds Holder to Card and reads the same table
            await using var v2 = open();
            await using (var session = v2.LightweightSession())
            {
                session.Store(new Bug6329V2.Invoice { Id = Guid.NewGuid(), Name = "new card", Payment = new Bug6329V2.Card("1234", "bob") });
                await session.SaveChangesAsync(Ct);
            }

            await using var query = v2.QuerySession();
            var docs = query.Query<Bug6329V2.Invoice>();

            // What loads, and what LINQ now agrees with
            var loaded = await docs.ToListAsync(Ct);
            loaded.Where(x => x.Payment.Value is Bug6329V2.Card).Select(x => x.Name).Order()
                .ShouldBe(["new card", "old card"]);

            (await names(docs.Where(x => x.Payment.Value is Bug6329V2.Card))).ShouldBe(["new card", "old card"]);
            (await names(docs.Where(x => !(x.Payment.Value is Bug6329V2.Card)))).ShouldBe(["old cash"]);
            (await names(docs.Where(x => x.Payment.Value is Bug6329Cash))).ShouldBe(["old cash"]);

            // A member that did not change still finds the old row
            (await names(docs.Where(x => ((Bug6329V2.Card)x.Payment.Value!).Last4 == "1234")))
                .ShouldBe(["new card", "old card"]);
        }

        [Fact]
        public async Task a_case_still_requires_the_property_that_tells_it_from_another_case()
        {
            await using var store = open();
            await using (var session = store.LightweightSession())
            {
                session.Store(new Bug6329V2.Ledger { Id = Guid.NewGuid(), Name = "deposit", Entry = new Bug6329V2.Deposited(10m) });
                session.Store(new Bug6329V2.Ledger { Id = Guid.NewGuid(), Name = "withdrawal", Entry = new Bug6329V2.Withdrawn(5m, "rent", "ann") });
                await session.SaveChangesAsync(Ct);
            }

            await using var query = store.QuerySession();
            var docs = query.Query<Bug6329V2.Ledger>();

            (await docs.Where(x => x.Entry.Value is Bug6329V2.Deposited).Select(x => x.Name).ToListAsync(Ct))
                .ShouldBe(["deposit"]);
            (await docs.Where(x => x.Entry.Value is Bug6329V2.Withdrawn).Select(x => x.Name).ToListAsync(Ct))
                .ShouldBe(["withdrawal"]);

            // Withdrawn is told from Deposited by what Deposited lacks, Reason and Teller, so those stay required;
            // Amount, which Deposited writes too, tells nothing apart and is not required
            var sql = docs.Where(x => x.Entry.Value is Bug6329V2.Withdrawn).ToCommand().CommandText;
            sql.ShouldContain("Reason");
            sql.ShouldContain("Teller");
            sql.ShouldNotContain("Amount");
        }
    }
}
