#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Marten;
using Marten.Exceptions;
using Marten.Patching;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Unions;

/// <summary>polecat#1234 parity: Patch().Set(x => x.Union.Value, ...) must be refused, not write a stray "value" node.</summary>
public class polecat_1234_patch_through_union_value: OneOffConfigurationsContext
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task patching_the_value_of_a_union_is_refused_and_nothing_is_written()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization());

        var target = new UnionOrder { Id = System.Guid.NewGuid(), Name = "x", Payment = new UnionPayment(new UnionCard("1234")) };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(target);
            await session.SaveChangesAsync(Ct);
        }

        await using (var session = theStore.LightweightSession())
        {
            Should.Throw<BadLinqExpressionException>(() =>
                    session.Patch<UnionOrder>(target.Id).Set(x => x.Payment.Value, new UnionCash(8m)))
                .Message.ShouldContain("a member of a case has no fixed path");
        }

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<UnionOrder>(target.Id, Ct))!.Payment.Value.ShouldBe(new UnionCard("1234"));
    }
}
