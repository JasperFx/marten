#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Linq.Members;
using Marten.Linq.Members.Unions;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;

namespace LinqTests.Unions;

/// <summary>
///     https://github.com/JasperFx/marten/issues/6292. A union member caches the members of its cases in a plain
///     <c>Dictionary</c>, and the union member is shared by every LINQ parse against the mapping, so concurrent
///     queries that cast the union to a case wrote that dictionary from several threads at once.
/// </summary>
public class Bug_6292_concurrent_union_case_queries: IAsyncLifetime
{
    private const string Schema = "bug_6292_unions";

    private static readonly (string Name, Expression<Func<UnionOrder, bool>> Filter, string[] Expected)[] Queries =
    [
        ("card by last4", x => ((UnionCard)x.Payment.Value!).Last4 == "5678", ["card-5678"]),
        ("cash as over 50", x => (x.Payment.Value as UnionCash)!.Amount > 50m, ["cash-250"]),
        ("cash under 50", x => ((UnionCash)x.Payment.Value!).Amount < 50m, ["cash-10"]),
        ("card as by last4", x => (x.Payment.Value as UnionCard)!.Last4 == "1234", ["card-1234"])
    ];

    private static DocumentStore newStore()
    {
        return DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = Schema;
            opts.UseSystemTextJsonForSerialization(EnumStorage.AsInteger);
            opts.RegisterDocumentType<UnionOrder>();
        });
    }

    public async ValueTask InitializeAsync()
    {
        await using var store = newStore();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(UnionOrder));

        await using var session = store.LightweightSession();
        foreach (var (name, payment) in new[]
                 {
                     ("card-1234", new UnionPayment(new UnionCard("1234"))),
                     ("card-5678", new UnionPayment(new UnionCard("5678"))),
                     ("cash-10", new UnionPayment(new UnionCash(10m))),
                     ("cash-250", new UnionPayment(new UnionCash(250m)))
                 })
        {
            session.Store(new UnionOrder { Id = Guid.NewGuid(), Name = name, Payment = payment });
        }

        await session.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => default;

    private static void onManyThreadsAtOnce(Action<int> action)
    {
        using var start = new Barrier(Environment.ProcessorCount);
        var failures = new ConcurrentQueue<Exception>();

        var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            try
            {
                action(i);
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();

        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();

        if (failures.TryDequeue(out var failure)) throw new AggregateException(failure);
    }

    [Fact]
    public void concurrent_union_case_queries_return_the_right_documents()
    {
        // Each store parses its first union-case queries against an empty case cache. One store in ten or so
        // corrupted the cache, thirty make it all but certain.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var store = newStore();

            onManyThreadsAtOnce(thread =>
            {
                using var session = store.QuerySession();
                for (var i = 0; i < Queries.Length; i++)
                {
                    var (name, filter, expected) = Queries[(thread + i) % Queries.Length];
                    session.Query<UnionOrder>().Where(filter).Select(x => x.Name).ToListAsync()
                        .GetAwaiter().GetResult().Order().ToArray()
                        .ShouldBe(expected, $"attempt {attempt}: {name}");
                }
            });
        }
    }

    [Fact]
    public void concurrent_parses_share_one_member_per_case()
    {
        var casts = new[]
        {
            new UnionCaseCast(typeof(UnionPayment), typeof(UnionCard), false, "((UnionCard)x.Payment.Value)"),
            new UnionCaseCast(typeof(UnionPayment), typeof(UnionCard), true, "(x.Payment.Value as UnionCard)"),
            new UnionCaseCast(typeof(UnionPayment), typeof(UnionCash), false, "((UnionCash)x.Payment.Value)"),
            new UnionCaseCast(typeof(UnionPayment), typeof(UnionCash), true, "(x.Payment.Value as UnionCash)")
        };

        // A fresh union member per attempt: the cache only races while it is being filled
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var options = new StoreOptions();
            options.Connection(ConnectionSource.ConnectionString);
            options.UseSystemTextJsonForSerialization(EnumStorage.AsInteger);

            var mapping = options.Storage.MappingFor(typeof(UnionOrder));
            var union = mapping.QueryMembers.FindMember(typeof(UnionOrder).GetProperty(nameof(UnionOrder.Payment))!)
                .ShouldBeOfType<UnionMember>();

            var found = new ConcurrentBag<(int Cast, IQueryableMember Member)>();

            onManyThreadsAtOnce(thread =>
            {
                for (var i = 0; i < casts.Length; i++)
                {
                    var cast = (thread + i) % casts.Length;
                    found.Add((cast, union.CaseMember(casts[cast])));
                }
            });

            // Every parse of a case is handed the member the union keeps for it
            foreach (var group in found.GroupBy(x => x.Cast))
            {
                var kept = union.CaseMember(casts[group.Key]);
                group.ShouldAllBe(x => ReferenceEquals(x.Member, kept), $"attempt {attempt}: {casts[group.Key].Expression}");
            }
        }
    }
}
