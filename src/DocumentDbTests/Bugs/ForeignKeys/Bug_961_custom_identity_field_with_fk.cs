using System;
using System.Threading.Tasks;
using Marten.Testing.Harness;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class foreign_key_regressions: OneOffConfigurationsContext
{
    public class FkTarget
    {
        public Guid SomeId { get; set; }
    }

    public class Document
    {
        public int Id { get; set; }
        public Guid TargetId { get; set; }
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_961_custom_identity_field_with_fk.can_build_the_fk_correctly")]
    public async Task can_build_the_fk_correctly()
    {
        StoreOptions(_ =>
        {
            _.Schema.For<FkTarget>().Identity(x => x.SomeId);

            _.Schema.For<Document>().ForeignKey<FkTarget>(a => a.TargetId);
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

}