#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using System.Collections.Generic;

namespace EventSourcingTests.Explorer;

#region aggregate-to-many sample types

public record MoneyDeposited(Guid AccountId, int Amount);
public record AccountFrozen(Guid AccountId);

public class Balance
{
    public Guid Id { get; set; }
    public int Amount { get; set; }
}

public partial class BalanceProjection: MultiStreamProjection<Balance, Guid>
{
    public BalanceProjection()
    {
        Identity<MoneyDeposited>(e => e.AccountId);
        Identity<AccountFrozen>(e => e.AccountId);
    }

    public void Apply(MoneyDeposited e, Balance b) => b.Amount += e.Amount;

    public bool ShouldDelete(AccountFrozen e) => true;
}

#endregion

[Collection("OneOffs")]
public class aggregate_to_many_tests: OneOffConfigurationsContext
{
    [Fact]
    public async Task finds_an_aggregate_projection_registered_inside_a_composite_projection()
    {
        // #6193: AggregateToManyAsync() looked only at the top-level projections, so a projection registered as a
        // stage of a composite threw "no aggregate projection" although every other aggregate fetch found it
        StoreOptions(opts =>
        {
            opts.Events.AddEventType<MoneyDeposited>();
            opts.Events.AddEventType<AccountFrozen>();

            opts.Projections.CompositeProjectionFor("Bug6193Balances", x => x.Add<BalanceProjection>());
        });

        var acctA = Guid.NewGuid();
        var acctB = Guid.NewGuid();
        var stream = Guid.NewGuid();

        theSession.Events.Append(stream, new MoneyDeposited(acctA, 100), new MoneyDeposited(acctB, 50),
            new MoneyDeposited(acctA, 25));
        await theSession.SaveChangesAsync();

        var aggregates = await theSession.Events.QueryAllRawEvents()
            .Where(e => e.StreamId == stream)
            .AggregateToManyAsync<Balance>();

        aggregates.Count.ShouldBe(2);
        aggregates.Single(x => x.Id == acctA).Amount.ShouldBe(125);
        aggregates.Single(x => x.Id == acctB).Amount.ShouldBe(50);
    }
}
