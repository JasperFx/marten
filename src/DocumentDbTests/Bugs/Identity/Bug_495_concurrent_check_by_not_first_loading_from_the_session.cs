using System;
using System.Threading.Tasks;
using JasperFx;
using Marten.Exceptions;
using Marten.Schema;
using Marten.Services;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

public partial class document_identity_shared_store_regressions: IntegrationContext
{

    [UseOptimisticConcurrency][DocumentAlias("foo")]
    public class Foo
    {
        public string Id { get; set; }
        public string Bar { get; set; }
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_495_concurrent_check_by_not_first_loading_from_the_session.cannot_overwrite_when_the_second_object_is_not_loaded_through_the_session_first")]
    public async Task cannot_overwrite_when_the_second_object_is_not_loaded_through_the_session_first()
    {
        var id = "foo/" + Guid.NewGuid().ToString("n");

        using (var session = theStore.LightweightSession())
        {
            session.Store(new Foo { Id = id });

            await session.SaveChangesAsync();
        }

        await Should.ThrowAsync<ConcurrencyException>(async () =>
        {
            using (var session = theStore.LightweightSession())
            {
                session.Store(new Foo { Id = id });

                await session.SaveChangesAsync();
            }
        });
    }

}
