using System;
using System.Threading.Tasks;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests;

// The collision on the default tenant, the collision within one conjoined tenant and the same stream id in two
// conjoined tenants moved to the shared EventAppendCompliance and ConjoinedEventTenancyCompliance (jasperfx#1472).
// What stays: a named tenant session on a store without conjoined event tenancy.
public class start_stream_should_enforce_that_it_is_a_new_stream: OneOffConfigurationsContext
{
    [Fact]
    public async Task throw_exception_if_start_stream_is_called_on_existing_stream_with_the_same_tenant()
    {
        var stream = Guid.NewGuid();
        const string tenantName = "Tenant";

        using (var session = theStore.LightweightSession(tenantName))
        {
            session.Events.StartStream(stream, new MembersJoined());
            await session.SaveChangesAsync();
        }

        using (var session = theStore.LightweightSession("Tenant"))
        {
            session.Events.StartStream(stream, new MembersJoined());

            await Should.ThrowAsync<ExistingStreamIdCollisionException>(async () =>
            {
                await session.SaveChangesAsync();
            });
        }
    }
}
