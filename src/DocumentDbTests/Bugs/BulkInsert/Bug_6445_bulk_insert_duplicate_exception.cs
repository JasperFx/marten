using System.Threading.Tasks;
using Marten;
using JasperFx;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6445. BulkInsertAsync in InsertsOnly mode surfaces Npgsql's raw PostgresException (23505) for an id that is
/// already stored, where Insert in a session raises DocumentAlreadyExistsException. Parked: translating it changes
/// the exception type existing callers catch (a catch (PostgresException) no longer matches), so whether to do it
/// outright or behind an opt-in is a design decision.
/// </summary>
public partial class bulk_insert_regressions
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6445_bulk_insert_duplicate_exception.inserts_only_duplicate_raises_document_already_exists",
        Skip = "Needs design: #6445")]
    public async Task inserts_only_duplicate_raises_document_already_exists()
    {
        StoreOptions(_ => { });
        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Target));

        var target = Target.Random();
        await theStore.BulkInsertAsync([target]);

        var ex = await Should.ThrowAsync<DocumentAlreadyExistsException>(
            () => theStore.BulkInsertAsync([target], BulkInsertMode.InsertsOnly));
        ex.DocumentType.ShouldBe(typeof(Target));
    }
}
