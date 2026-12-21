# Resiliency Policies

::: info
Marten's previous, homegrown `IRetryPolicy` mechanism was completely replaced by [Polly](https://www.nuget.org/packages/polly) in Marten V7.
:::

Out of the box, Marten is using [Polly.Core](https://www.pollydocs.org/) for resiliency on most operations with this setup:

<!-- snippet: sample_default_polly_setup -->
<a id='snippet-sample_default_polly_setup'></a>
```cs
// default Marten policies. A command that timed out is not retried: it has already spent
// the whole CommandTimeout, and every retry would hold the caller for that long again.
return builder
   .AddRetry(new()
    {
        ShouldHandle = new PredicateBuilder()
            .Handle<NpgsqlException>(e => !IsTimeout(e))
            .Handle<MartenCommandException>(e => !IsTimeout(e))
            .Handle<EventLoaderException>(e => !IsTimeout(e)),
        MaxRetryAttempts = 3,
        Delay = TimeSpan.FromMilliseconds(50),
        BackoffType = DelayBackoffType.Exponential
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten/Util/ResilientPipelineBuilderExtensions.cs#L21-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_default_polly_setup' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The general idea is to have _some_ level of retry with an exponential backoff on typical transient errors encountered
in database usage (network hiccups, a database being too busy, etc.).

A command that timed out — an `NpgsqlException` wrapping a `TimeoutException`, possibly inside a
`MartenCommandException` — is the exception. That attempt has already waited out the whole `CommandTimeout`, plus
Npgsql's cancel request, so retrying it three times would hold the caller for four timeouts instead of one. The
timeout is surfaced to the caller at once, as it already is on the commit path below. Connection-pool exhaustion
reaches you in the same shape, so it is not retried either. See
[Handle a timeout outside Marten](#handle-a-timeout-outside-marten) for what to do with the one you now get on the
first attempt.

A **server-side** timeout counts the same way. If you set `statement_timeout` on the role, the database or the
connection string — a very common production setup — PostgreSQL cancels the query itself and reports
`57014 query_canceled`, with no `TimeoutException` anywhere in the exception. That is treated as a timeout too, so
those deployments get the same single attempt rather than four. Cancellation you asked for arrives as `57014` as
well, and is equally right not to retry.

## Committing a unit of work is retried differently

That policy governs reads and other **idempotent** work. Committing a session is not idempotent: one
`SaveChangesAsync()` is a single transaction carrying document writes **and** event appends, and appending the same
events a second time is not something anything downstream can detect or undo.

The catch is that a client cannot always tell whether the previous attempt failed. If PostgreSQL answered with an
error, the transaction is definitively gone and a retry starts clean. But if the failure happened at the I/O layer —
a read timeout, a dropped connection — the `ROLLBACK` never reached the server, and "the transaction rolled back"
and "the transaction committed and the reply was lost" look exactly the same from here. Retrying there can duplicate
every event in the batch. (This is what [#5262](https://github.com/JasperFx/marten/issues/5262) turned out to be.)

So commits run through a second, deliberately narrower pipeline:

<!-- snippet: sample_default_write_polly_setup -->
<a id='snippet-sample_default_write_polly_setup'></a>
```cs
// Marten's policy for committing a unit of work. A commit is NOT idempotent -- replaying it
// appends the same events a second time -- so unlike the read policy, this one retries only
// when the previous attempt is KNOWN to have left nothing behind.
return builder
    .AddRetry(new RetryStrategyOptions
    {
        ShouldHandle = args => new ValueTask<bool>(
            args.Outcome.Exception is { } e && WriteRetryClassifier.IsSafeToRetry(e)),
        MaxRetryAttempts = 3,
        Delay = TimeSpan.FromMilliseconds(50),
        BackoffType = DelayBackoffType.Exponential
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten/Util/ResilientPipelineBuilderExtensions.cs#L91-L106' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_default_write_polly_setup' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`SaveChangesAsync()` is retried when, and only when:

- **PostgreSQL reported a transient error itself.** The transaction is known to be gone, and the condition may pass:
  `serialization_failure` (40001), `deadlock_detected` (40P01), `transaction_rollback` (40000), the resource class
  (53000, 53100, 53200, 53300, 53400), the lock-contention class (55000, 55006, 55P03), `cannot_connect_now` (57P03),
  and the server-side system errors 58000 / 58030.
- **Marten's own post-processing threw** while reading results back, with the connection healthy. Marten rolls the
  batch back itself in that case, so the outcome is known.

It is **not** retried when the outcome cannot be established — a command timeout, a connection dropped mid-batch, or
any SQLSTATE that arrives as the connection is being torn down (the whole `08xxx` class, `admin_shutdown`,
`crash_shutdown`, `idle_session_timeout`, `transaction_resolution_unknown`, `statement_completion_unknown`,
`query_canceled`). It is also not retried for deterministic failures such as constraint violations or syntax errors,
where a replay produces the identical error.

::: warning
This is deliberately **not** `NpgsqlException.IsTransient`. Npgsql's definition of transient is built for idempotent
work, so it includes the entire connection-exception class plus `admin_shutdown`, `crash_shutdown`,
`idle_session_timeout` and `transaction_resolution_unknown` — every one of which means the connection died, possibly
with a `COMMIT` in flight. That is the right answer for a `SELECT` and the wrong one for an append.

Note also that connection-pool exhaustion — where nothing was ever sent and a replay would be perfectly safe —
reaches you as an `NpgsqlException` wrapping a `TimeoutException`, which is structurally identical to a read timeout
that stalled halfway through a batch. Since the two cannot be told apart from the exception, both surface to the
caller rather than being guessed at. The read policy inherited that ambiguity when it stopped retrying timeouts:
pool exhaustion is no longer retried there either, which is a deliberate trade of a retry that might have cleared
in 50-350 ms against the four-timeouts-instead-of-one behavior that ambiguity was buying.
:::

### A transaction the caller owns is never retried <Badge type="tip" text="10.5.1" /> <Badge type="warning" text="behavior change" /> {#a-transaction-the-caller-owns-is-never-retried}

A replay needs a fresh transaction. When the session runs inside a transaction that belongs to you, through
`SessionOptions.ForTransaction(transaction)` or an ambient `TransactionScope`
(`SessionOptions.ForCurrentTransaction()` / `EnlistInAmbientTransactionScope()`), Marten cannot begin one: by the
time a commit fails, PostgreSQL has aborted your transaction, and every replay would run into that same aborted
transaction. So in those sessions `SaveChangesAsync()` skips the write policy entirely, whatever the isolation level
and whatever policy you configured with `ConfigureWritePolly()`. It is attempted once, and you get the original
failure, a `deadlock_detected` (40P01) for example, so your own retry can replay **your** unit of work, which is the
only thing that can succeed.

Before 10.5.1 Marten replayed the batch inside the aborted transaction, waited through the back-off, and then threw
the replay's `in_failed_sql_transaction` (25P02) failure instead of the deadlock that actually happened
([#6360](https://github.com/JasperFx/marten/issues/6360)). The same applies to `ForTransaction(transaction,
shouldAutoCommit: true)`: Marten commits that transaction for you, but it is still yours, and Marten cannot start
another in its place.

Relatedly, the default write policy never retries a `SessionTransactionUnusableException`, whatever failure made the
transaction unusable.

## Handle a timeout outside Marten

Neither pipeline retries a timeout, so one reaches your code on the first attempt. That is not a gap waiting to be
filled with a more clever retry — **there is no retry Marten can perform that would help.**

The usual suggestion is to cycle a fresh connection before retrying. Marten's default `AutoClosingLifetime`
**already does that**: the retried delegate is the whole lifetime call, which opens a connection, runs the command
and closes it, so every attempt has had its own connection all along. It makes no difference, because a timeout is
never a connection-health problem:

| What happened | The connection afterwards | What a fresh connection does |
| --- | --- | --- |
| `CommandTimeout` expired, server responsive | healthy and open | nothing — the query is slow, and it is equally slow on a new connection |
| `CommandTimeout` expired, server unreachable | broken | also fails, after another full timeout |
| `statement_timeout` cancelled the query | healthy and open | runs the same query against the same clock |
| Connection pool exhausted | n/a | a connection is precisely what cannot be had |

So the retry has to happen somewhere that can do something different. In order of preference:

1. **Fix the timeout budget.** A query that runs past `CommandTimeout` usually wants an index, a narrower filter, or
   a larger `CommandTimeout` — not a second attempt. Marten exposes the per-session value through
   `SessionOptions.Timeout` and the store-wide default through `StoreOptions.CommandTimeout`.
2. **Retry the whole unit of work from a message handler.** A [Wolverine](https://wolverinefx.net) message retry
   re-runs the handler, which constructs a **fresh session, a fresh connection and a fresh timeout budget**, and
   re-derives the work from the incoming message rather than replaying operations computed against a snapshot that
   may no longer hold. That is the one retry shape that can genuinely differ from the first attempt, and on the
   commit path it is also the only safe one — replaying the old batch can append the same events twice.
3. **Retry around your own call site** if you are not using Wolverine: catch the exception outside the `using` block
   for the session, build a new session, and redo the work. The key is that the retry is outside the session, not
   inside it. Retrying with the session still open gets you nothing on a read, and on a session pinned to one connection
   (after `BeginTransactionAsync()` or `GetConnectionAsync()`) it can get you a `25P02` instead of the original error.

::: tip
Do not reach for `ConfigurePolly` to put timeout retries back. It governs reads only, so it cannot restore the
commit behavior anyway, and the table above is why it would not pay on reads either.
:::

## The async daemon builds a failed batch again

The async daemon is the one place where Marten does retry a timeout. When building a projection batch fails for a
transient reason (a dropped connection, a deadlock, a command timeout, an exhausted connection pool), the daemon
throws that batch away and builds it again from the same events with new sessions, which is the "retry the whole unit
of work" shape from the list above. It does that under every projection error policy (`Park`, `Pause` and `Skip`),
through its own small pipeline:

<!-- snippet: sample_default_daemon_batch_polly_setup -->
<a id='snippet-sample_default_daemon_batch_polly_setup'></a>
```cs
// Marten's policy for building an async projection batch again after a transient failure:
// a dropped connection, a deadlock, a command timeout or an exhausted connection pool
return builder
    .AddRetry(new RetryStrategyOptions
    {
        ShouldHandle = args => new ValueTask<bool>(
            args.Outcome.Exception is { } e && TransientFailures.IsTransient(e) &&
            !ProjectionExceptions.IsSystemicDatabaseFailure(e)),
        MaxRetryAttempts = DaemonBatchRetryAttempts,
        Delay = TimeSpan.FromMilliseconds(250),
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten/MartenResiliencePipelineBuilderExtensions.cs#L44-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_default_daemon_batch_polly_setup' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`DaemonBatchRetryAttempts` is 3, so a batch is built at most 4 times. Each command inside the batch still goes through
the read pipeline above, so this one is kept small on purpose. When it gives up, the shard pauses and its `ShardFailure.IsTransient` is true, so
Wolverine or CritterWatch can restart it later. A failure that isn't transient, including any failure in your
projection's own code, goes straight to the error policy. How the daemon treats transient failures under each error
policy is described in [Transient failures](https://shared-libs.jasperfx.net/events/parked-identities#transient-failures)
in the JasperFx documentation.

To change it, replace the store's daemon pipeline with `ConfigureDaemonPolly()`, new in Marten 10:

<!-- snippet: sample_configure_daemon_polly -->
<a id='snippet-sample_configure_daemon_polly'></a>
```cs
// More patience for a load spike than the default 3 retries
opts.ConfigureDaemonPolly(builder =>
{
    builder.AddRetry(new RetryStrategyOptions
    {
        MaxRetryAttempts = 5,
        BackoffType = DelayBackoffType.Exponential,
        Delay = TimeSpan.FromMilliseconds(100)
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/Resiliency/transient_batch_build_failures.cs#L151-L164' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_daemon_polly' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The daemon only hands this pipeline a failure it already judged transient, so a plain `AddRetry()` is enough. An empty
pipeline turns the retries off, and the shard pauses on the first transient failure:

<!-- snippet: sample_configure_daemon_polly_without_retries -->
<a id='snippet-sample_configure_daemon_polly_without_retries'></a>
```cs
// Pause the shard on the first transient failure, with no retries
opts.ConfigureDaemonPolly(_ => { });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/Resiliency/transient_batch_build_failures.cs#L190-L195' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_daemon_polly_without_retries' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To keep the default and add to it, start the builder with `AddMartenDaemonBatchDefaults()`. Polly runs the strategies
in the order you add them, so a strategy added before it wraps Marten's retries and one added after it runs inside
each attempt. This one waits out a longer outage:

<!-- snippet: sample_configure_daemon_polly_from_the_default -->
<a id='snippet-sample_configure_daemon_polly_from_the_default'></a>
```cs
// Keep Marten's default retries, and when they run out, wait 5 seconds
// and run them once more before the shard pauses
opts.ConfigureDaemonPolly(builder => builder
    .AddRetry(new RetryStrategyOptions
    {
        MaxRetryAttempts = 1,
        Delay = TimeSpan.FromSeconds(5)
    })
    .AddMartenDaemonBatchDefaults());
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DaemonTests/Resiliency/daemon_batch_pipeline_defaults.cs#L71-L83' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_daemon_polly_from_the_default' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`ConfigurePolly` doesn't change the daemon's pipeline, and `ConfigureDaemonPolly` doesn't change the pipeline each
command runs through. A retry on both multiplies.

## Replacing or extending the policies

You can **replace** Marten's Polly configuration through:

<!-- snippet: sample_configure_polly -->
<a id='snippet-sample_configure_polly'></a>
```cs
using var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    opts.ConfigurePolly(builder =>
    {
        builder.AddRetry(new()
        {
            ShouldHandle = new PredicateBuilder().Handle<NpgsqlException>().Handle<MartenCommandException>(),
            MaxRetryAttempts = 10, // this is excessive, but just wanted to show something different
            Delay = TimeSpan.FromMilliseconds(50),
            BackoffType = DelayBackoffType.Linear
        });
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/ErrorHandling.cs#L12-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_polly' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or you can **extend** default marten configuration with your custom policies. Your strategies are added before Marten's defaults, so they wrap them: a retry you add multiplies with Marten's three.

<!-- snippet: sample_extend_polly -->
<a id='snippet-sample_extend_polly'></a>
```cs
using var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    opts.ExtendPolly(builder =>
    {
        // custom policies are configured before marten default policies
        builder.AddRetry(new()
        {
            // retry on your custom exceptions (ApplicationException as an example)
            ShouldHandle = new PredicateBuilder().Handle<ApplicationException>(),
            MaxRetryAttempts = 3,
            Delay = TimeSpan.FromMilliseconds(50),
            BackoffType = DelayBackoffType.Linear
        });
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/ErrorHandling.cs#L35-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_extend_polly' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
`ConfigurePolly` and `ExtendPolly` govern the read pipeline only — they deliberately leave the commit path on
Marten's write defaults, so that tuning retries for reads cannot silently take the replay protection off a
non-idempotent write. Use `ConfigureWritePolly` / `ExtendWritePolly` when you mean to change commits as well:

<!-- snippet: sample_extend_write_polly -->
<a id='snippet-sample_extend_write_polly'></a>
```cs
opts.ExtendWritePolly(builder =>
{
    builder.AddRetry(new()
    {
        ShouldHandle = new PredicateBuilder().Handle<ApplicationException>(),
        MaxRetryAttempts = 3,
        Delay = TimeSpan.FromMilliseconds(50),
        BackoffType = DelayBackoffType.Linear
    });
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/ErrorHandling.cs#L60-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_extend_write_polly' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you replace the write pipeline outright with `ConfigureWritePolly`, you take on responsibility for the
duplicate-append hazard described above.
:::
