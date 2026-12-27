using System;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6441. BulkInsertDocumentsAsync groups documents by runtime type, and each group of the temporary-table modes
/// created "{root table}_temp" in the call's one transaction. Two sub-classes of one hierarchy share the root's
/// table, so the second group's create failed with 42P07 and nothing was stored.
/// </summary>
public partial class bulk_insert_regressions
{
    [Theory(DisplayName = "DocumentDbTests.Bugs.Bug_6441_bulk_insert_of_two_sub_classes_in_temp_table_modes.two_sub_classes_of_one_hierarchy")]
    [InlineData(BulkInsertMode.InsertsOnly)]
    [InlineData(BulkInsertMode.IgnoreDuplicates)]
    [InlineData(BulkInsertMode.OverwriteExisting)]
    [InlineData(BulkInsertMode.OverwriteIfVersionMatches)]
    public async Task two_sub_classes_of_one_hierarchy(BulkInsertMode mode)
    {
        StoreOptions(opts =>
        {
            opts.Schema.For<User>()
                .AddSubClass<AdminUser>()
                .AddSubClass<SuperUser>();
        });

        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(User));

        var admin = new AdminUser { Id = Guid.NewGuid(), UserName = "admin" };
        var super = new SuperUser { Id = Guid.NewGuid(), UserName = "super" };

        await theStore.BulkInsertDocumentsAsync(new object[] { admin, super }, mode);

        await using var query = theStore.QuerySession();
        (await query.Query<AdminUser>().CountAsync()).ShouldBe(1);
        (await query.Query<SuperUser>().CountAsync()).ShouldBe(1);
        (await query.LoadAsync<User>(admin.Id)).ShouldBeOfType<AdminUser>();
        (await query.LoadAsync<User>(super.Id)).ShouldBeOfType<SuperUser>();
    }
}
