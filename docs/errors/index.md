# Error Reference <Badge type="tip" text="10.0" />

These pages explain the exceptions Marten itself throws, and what to do about each one.

Each of these exceptions points at its page in two places:

- `Exception.HelpLink`
- the last line of its message, `See https://martendb.io/errors/...`

So the link survives into a log line or a dead letter.

| Exception | Namespace |
| --- | --- |
| [BadLinqExpressionException](./bad-linq-expression-exception) | `JasperFx` |
| [MartenCommandException](./marten-command-exception) | `Marten.Exceptions` |
| [ConcurrentUpdateException](./concurrent-update-exception) | `Marten.Exceptions` |
| [SessionTransactionUnusableException](./session-transaction-unusable-exception) | `Marten.Exceptions` |
| [MartenSchemaException](./marten-schema-exception) | `Marten.Exceptions` |
| [DocumentIdTypeMismatchException](./document-id-type-mismatch-exception) | `Marten.Exceptions` |
| [InvalidCompiledQueryException](./invalid-compiled-query-exception) | `Marten.Exceptions` |
| [AmbiguousFullTextIndexException](./ambiguous-full-text-index-exception) | `Marten.Exceptions` |
| [DefaultTenantUsageDisabledException](./default-tenant-usage-disabled-exception) | `Marten.Exceptions` |
| [InvalidStreamOperationException](./invalid-stream-operation-exception) | `Marten.Exceptions` |
| [StreamTypeMissingException](./stream-type-missing-exception) | `Marten.Exceptions` |

## Exceptions shared with Polecat and Fisher

Marten also throws exceptions from JasperFx and JasperFx.Events, the libraries it shares with Polecat and Fisher, either
directly or through its own subclasses. Those have one page each for all three stores, in the
[shared error reference](https://shared-libs.jasperfx.net/errors/):

- [ConcurrencyException](https://shared-libs.jasperfx.net/errors/concurrency-exception)
- [StreamLockedException](https://shared-libs.jasperfx.net/errors/stream-locked-exception)
- [EventStreamUnexpectedMaxEventIdException](https://shared-libs.jasperfx.net/errors/event-stream-unexpected-max-event-id-exception)
- [DcbConcurrencyException](https://shared-libs.jasperfx.net/errors/dcb-concurrency-exception)
- [ExistingStreamIdCollisionException](https://shared-libs.jasperfx.net/errors/existing-stream-id-collision-exception)
- [NonExistentStreamException](https://shared-libs.jasperfx.net/errors/non-existent-stream-exception)
- [ArchivedStreamException](https://shared-libs.jasperfx.net/errors/archived-stream-exception)
- [UnknownTenantIdException](https://shared-libs.jasperfx.net/errors/unknown-tenant-id-exception)
- [DisabledTenantException](https://shared-libs.jasperfx.net/errors/disabled-tenant-exception)
- [InvalidProjectionException](https://shared-libs.jasperfx.net/errors/invalid-projection-exception)
- [ApplyEventException](https://shared-libs.jasperfx.net/errors/apply-event-exception)
- [ProgressionProgressOutOfOrderException](https://shared-libs.jasperfx.net/errors/progression-progress-out-of-order-exception)
- [UnknownEventTypeException](https://shared-libs.jasperfx.net/errors/unknown-event-type-exception)
- [EventDeserializationFailureException](https://shared-libs.jasperfx.net/errors/event-deserialization-failure-exception)

The `JFXEVT` build diagnostics from the event source generator Marten bundles are listed on the shared
[Build Diagnostics](https://shared-libs.jasperfx.net/codegen/diagnostics) page.
