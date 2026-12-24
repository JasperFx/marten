using System;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace DaemonTests.KeepPriorVersion;

/// <summary>
///     marten#6420: one store, one event graph and one daemon run two versions of a projection next to each other, each
///     with documents of its own.
/// </summary>
public class two_versions_in_one_store: KeepPriorVersionContext
{
    [Fact]
    public async Task both_versions_build_documents_of_their_own()
    {
        var stream = Guid.NewGuid();

        // The release that is being served: version 1 alone
        Release1();
        await Append(stream, new Counted(1), new Counted(2), new Counted(3));
        await CatchUp();

        // The next release: version 2, which keeps version 1. History is only reprocessed for version 2
        Release2();
        await CatchUp();

        (await tallyIn("mt_doc_tally", stream)).ShouldBe("6 by release 1");
        (await tallyIn("mt_doc_tally_2", stream)).ShouldBe("6 by release 2");

        await Append(stream, new Counted(4));
        await CatchUp();

        (await tallyIn("mt_doc_tally", stream)).ShouldBe("10 by release 2");
        (await tallyIn("mt_doc_tally_2", stream)).ShouldBe("10 by release 2");
    }

    private async Task<string> tallyIn(string table, Guid id) => (string)await Scalar(
        $"select (data ->> 'Total') || ' by ' || (data ->> 'WrittenBy') from {SchemaName}.{table} where id = '{id}'");
}
