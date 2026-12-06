# InvalidStreamOperationException

`Marten.Exceptions.InvalidStreamOperationException` in the `Marten` package.

An operation on an event stream can't be carried out as asked. The message says which. Marten throws it, for example,
when:

- You call `ProjectLatestForCommit()`, then change the stream's expected version in the same session, by fetching it for
  writing again or appending with a new expected version. The aggregate it returned no longer matches what the
  session will commit.
- You un-archive a stream when a live stream with the same identity was started after it was archived.

## What to do

- Call `ProjectLatestForCommit()` after the last change to the stream in the session.
- Before un-archiving, archive or delete the live stream that took the identity.

## Related

- [ArchivedStreamException](https://shared-libs.jasperfx.net/errors/archived-stream-exception)
- [StreamTypeMissingException](./stream-type-missing-exception)

<AiSkillCallout covers="Marten.Exceptions.InvalidStreamOperationException" />
