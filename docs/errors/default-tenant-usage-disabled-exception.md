# DefaultTenantUsageDisabledException

`Marten.Exceptions.DefaultTenantUsageDisabledException` in the `Marten` package. It derives from
`JasperFx.Events.DefaultTenantUsageDisabledException`, so a `catch` of the shared type catches it on Marten, Polecat and
Fisher alike.

A session or the async daemon was opened against the default tenant, and the store doesn't allow that. Under
database-per-tenant multi-tenancy the default tenant has no database of its own, so this is the default as soon as
you configure it.

## What to do

- Open the session for a tenant: `store.LightweightSession("tenant1")`, or `ForTenant()` on an existing session.
- In ASP.NET Core or Wolverine, make sure the tenant is detected for the request or message before the session is
  opened.
- If you do want a default tenant, give it a database in the tenancy configuration.

## Related

- [UnknownTenantIdException](https://shared-libs.jasperfx.net/errors/unknown-tenant-id-exception)
- [Multi-tenancy with database per tenant](/multi-tenancy/database-per-tenant)

<AiSkillCallout covers="Marten.Exceptions.DefaultTenantUsageDisabledException,JasperFx.Events.DefaultTenantUsageDisabledException" />
