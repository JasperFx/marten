using System;
using System.Threading.Tasks;
using Marten;
using JasperFx;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DocumentDbTests.Indexes;

public class Voucher
{
    public Guid Id { get; set; }
    public string Code { get; set; }
    public Guid? CustomerId { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
}

public class index_option_samples: OneOffConfigurationsContext
{
    [Fact]
    public async Task more_index_options()
    {
        StoreOptions(opts =>
        {
            #region sample_more_index_options

            opts.Schema.For<Voucher>()
                .Duplicate(x => x.RedeemedAt)
                .Index(x => x.Code, x =>
                {
                    x.IsUnique = true;

                    // Treat nulls as equal, so that only one document can have no Code
                    x.NullsNotDistinct = true;

                    // Copy other columns of the table into the index
                    x.IncludeColumns = ["redeemed_at"];
                })
                .Index(x => x.CustomerId, x =>
                {
                    x.SortOrder = SortOrder.Desc;
                    x.NullsSortOrder = NullsSortOrder.Last;

                    // Leave free space in the index pages for later updates
                    x.FillFactor = 80;
                });

            #endregion
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        // The options survive a round trip, so the index isn't rebuilt every time
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();

        theSession.Store(new Voucher { Id = Guid.NewGuid() }, new Voucher { Id = Guid.NewGuid() });
        await Should.ThrowAsync<DocumentAlreadyExistsException>(() => theSession.SaveChangesAsync());
    }

    [Fact]
    public async Task collation()
    {
        StoreOptions(opts => opts.Schema.For<Voucher>().Index(x => x.Code, x => x.Collation = "C"));

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }

    [Fact]
    public async Task foreign_key_update_action()
    {
        StoreOptions(opts =>
        {
            #region sample_foreign_key_update_action

            opts.Schema.For<Issue>().ForeignKey<User>(x => x.AssigneeId, fk =>
            {
                fk.DeleteAction = CascadeAction.SetNull;
                fk.UpdateAction = CascadeAction.Cascade;
            });

            #endregion
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await theStore.Storage.Database.AssertDatabaseMatchesConfigurationAsync();
    }
}
