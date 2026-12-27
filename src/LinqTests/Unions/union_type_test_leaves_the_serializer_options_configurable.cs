#nullable enable
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Marten;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Unions;

/// <summary>
///     Parity with polecat#1294/#1295: describing a union's cases for a LINQ type test reads JSON metadata from the
///     store's serializer options, and must not make them read-only as a side effect, or a later
///     <see cref="SystemTextJsonSerializer.Configure" /> call throws. The query runs over an empty table, so nothing
///     is serialized or deserialized for the documents themselves.
/// </summary>
public class union_type_test_leaves_the_serializer_options_configurable: OneOffConfigurationsContext
{
    [Fact]
    public async Task a_union_type_test_leaves_the_options_configurable()
    {
        var serializer = new SystemTextJsonSerializer();
        StoreOptions(opts =>
        {
            opts.Serializer(serializer);
            opts.RegisterDocumentType<UnionOrder>();
        });

        await using var query = theStore.QuerySession();
        (await query.Query<UnionOrder>().Where(x => x.Payment.Value is UnionCard).ToListAsync()).ShouldBeEmpty();

        Should.NotThrow(() =>
            serializer.Configure(o => o.NumberHandling = JsonNumberHandling.AllowReadingFromString));
    }
}
