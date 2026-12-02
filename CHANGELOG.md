# Changelog

All notable changes to the Polochon kernel are documented in this file.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.7.1] - Unreleased

Fix release: a valid message is never erased or dead-lettered any more. A message leaves its inbox
or outbox only once its outcome is written; only an **invalid** message (it cannot be read back, or
its handling says it is invalid) goes to the error queue, and only once the error queue has it. A
valid message whose handling or delivery fails is a fault of the process, not of the message: it
stays where it is and is retried, however often it fails. Released by tagging `v0.7.1`.

### Fixed

- `InboxProcessor`, `ModuleBase.ProcessInboxAsync()` and `DrainInboxAsync<TModule>()` no longer
  dead-letter, then delete, a valid message whose handler throws. It is left in the inbox and
  retried by a later drain, and the drain goes on with the next message. Only an invalid message
  is dead-lettered (see `PoisonMessageException.IsPoison`). An error queue that fails is no longer
  swallowed: the message stays in the inbox, and the failure is reported.
- `AzureQueueInbox` no longer rejects a valid message as poison once its dequeue count exceeds
  `MaxDequeueCount`: it is handed out again, with a warning logged.
- `AzureQueueInbox` no longer deletes a message whose error-queue write failed (an unreadable
  envelope, or one dead-lettered by its handler): the write now throws, and the message stays in
  the inbox queue.
- `AzureQueueInbox` receives one message at a time, and keeps it invisible while it is handled by
  renewing its visibility timeout. It used to receive batches of up to 32 messages under a single
  timeout while handling them one by one, so later messages of a batch could become visible again,
  be handled twice, and fail to be deleted because of an outdated pop receipt.
- `SqlServerOutbox` no longer dead-letters a valid message after `MaxAttempts` failed deliveries,
  nor rejects as poison a row leased more than `MaxAttempts` times. It stays pending and is retried
  after a delay that doubles with each attempt. A row that cannot be read back (invalid JSON, a type
  that is not an integration event) is now written to the error queue with its original content
  before it is marked processed (it used to be only marked processed), and stays pending if the
  error queue fails.
- A message whose type the reading process cannot load - e.g. raised by a newer version during a
  rolling deployment - is no longer dead-lettered (`AzureQueueInbox`) or marked processed
  (`SqlServerOutbox`): it is kept and retried, with a warning, until a process that knows the type
  reads it.
- `MemoryOutbox` retries an abandoned message on the next relay pass instead of dropping it.

### Added

- `PoisonMessageException`, and `PoisonMessageException.IsPoison(exception)`: which exceptions mark
  a message as invalid - a `PoisonMessageException`, a `MessageValidationException`, an
  `IntegrationEventHandlingException` flagged as poison (new `IsPoison`), or an `AggregateException`
  of those. Throw it from a handler to have a message dead-lettered.
- `IntegrationEventToCommandHandler.IsPoison(CommandResult)`: whether a failed result of the mapped
  command means the event is invalid (dead-lettered) rather than retried. Defaults to a validation
  failure (`IntegrationEventHandlingException.IsValidationFailure(result)`); override it to also
  dead-letter business rejections, e.g. every failure but `ResultCode.UnexpectedError`. The new
  `IntegrationEventHandlingException(event, result, isPoison)` constructor carries the decision.
- `IInboxReceiver.ReceiveMessagesAsync()` and `InboxMessage`: inbox messages settled explicitly
  with `CompleteAsync()` (removed), `DeadLetterAsync(reason)` (written to the error queue, then
  removed; throws and keeps the message if the error queue fails) or `AbandonAsync(reason)` (left in
  the inbox for a later attempt), with their `Attempt` number. Implemented by the in-memory and Azure
  Queue inboxes, and used by the inbox processor when the module's inbox implements it.
- `IErrorQueue.PublishUnreadableMessageAsync(UnreadableMessage, exception)`: records a message that
  could not be read back, with its original content and origin (see Breaking).
- `InboxDrainResult.DeadLettered` and `InboxDrainResult.Error` (the first failure that left a
  message in the inbox), and `InboxProcessingOptions.RetryDelay` (default 5 seconds): how long the
  inbox processor waits before reading the inbox again after such a failure.
- `InboxProcessingOptions.MaxConsecutiveFailures` (default 3): a drain goes on past a failing
  message, so one bad message does not hold the others back, but stops after that many failures in
  a row, when a shared dependency is likely down.
- `PersistentInboxOptions.VisibilityTimeout` (default 1 minute) and
  `PersistentInboxOptions.DequeueCountWarningThreshold` (default 5).
  `IQueueClientProxy.UpdateMessageVisibilityAsync`, used to renew a message's visibility.
  `ErrorMessageEnvelope.SourceQueue`, `SourceMessageId` and `DequeueCount`.
- `SqlServerOutboxOptions.RetryDelay` (default 5 seconds), `MaxRetryDelay` (default 5 minutes) and
  `AttemptWarningThreshold` (default 5).
- The in-memory inbox and outbox publish their backlog as gauges on the module's meter:
  `polochon.messaging.memory.pending`, `polochon.messaging.memory.oldest_age` and
  `polochon.messaging.memory.max_attempt`, tagged `polochon.queue` (`inbox` or `outbox`). They are
  not durable, and never drop a valid message: a message stuck in memory only goes away with a
  restart, so alert on these.

### Changed

- **Behavior:** a handler failure is retried instead of dead-lettered. A message whose handler
  keeps throwing - including an `IntegrationEventToCommandHandler` whose command reports a business
  failure (a `BusinessRuleException` code) - is now retried forever, with errors logged. Migration:
  override `IsPoison(CommandResult)` on converters whose rejections must be dead-lettered, or throw a
  `PoisonMessageException` from a handler. `InboxDrainResult.Failed` now counts both the messages dead-lettered and
  those left in the inbox; `Error` says whether one was left.
- `IErrorQueue` implementations must throw when they cannot record a message: the message is only
  removed from its source once recorded.
- `IInboxReader.ReadAllMessagesAsync()` on `AzureQueueInbox` deletes a message once the next one is
  requested, and keeps it if the caller's loop stops first (e.g. its body throws). It now throws when
  an unreadable message cannot be written to the error queue.
- `MemoryErrorQueue` keeps the last 1,000 entries of each kind instead of every entry (every entry
  is still logged).
- `MemoryInbox` is documented as not durable: a message is lost if the process stops while it is
  being handled.

### Deprecated

- `PersistentInboxOptions.MaxDequeueCount`: now only sets `DequeueCountWarningThreshold`. Migration:
  rename it; nothing is rejected for its dequeue count any more.
- `SqlServerOutboxOptions.MaxAttempts`: now only sets `AttemptWarningThreshold`. Migration: rename
  it; nothing is dead-lettered for its attempt count any more. Tune `RetryDelay`/`MaxRetryDelay`
  instead.

### Breaking (implementations only)

- `IErrorQueue` has a new member, `PublishUnreadableMessageAsync`: a custom error queue must
  implement it, writing the unreadable message's content and origin wherever it keeps failures (and
  throwing when it cannot).
- `IQueueClientProxy` has a new member, `UpdateMessageVisibilityAsync`: a custom implementation (e.g.
  a test fake) must add it.
- Code only calling the kernel's APIs is unaffected.

## [0.7.0] - 2026-12-02

Minor release with breaking changes (pre-1.0): the outbox reader contract now settles every
message it reads, so a durable outbox can retry them. Released by tagging `v0.7.0`.

### Added

- `Polochon.Messaging.SqlServer`: a durable, transactional outbox stored in the module's own SQL
  Server database. `modelBuilder.AddPolochonOutbox()` maps its table (with filtered indexes over
  pending and processed rows) into the module's `DbContext`, and
  `WithSqlServerOutbox<TModule, TContext>(SqlServerOutboxOptions?)` makes it the module's outbox.
  `UnitOfWork<TContext>` then saves integration events in the same transaction as the changes that
  raised them, and the event bus relays them at least once:
  - readers lease pending rows (`UPDLOCK, READPAST`), so several processes never relay the same
    row at once. A lease is only held during delivery and expires after `LeaseDuration`
    (default 5 minutes) if its process crashes;
  - a failed delivery is retried, and after `MaxAttempts` (default 5) the message goes to the
    module's `IErrorQueue`. A row leased more than `MaxAttempts` times without ever completing is
    rejected as poison;
  - processed rows older than `Retention` (default 1 day) are deleted during reads, at most every
    `CleanupInterval` (default 5 minutes), in batches of `CleanupBatchSize` (default 500). Pending
    rows are never deleted;
  - the table is only read when this process committed a message since the last read, or every
    `IdlePollInterval` (default 10 seconds);
  - before saving, each event is checked to be read back unchanged (`VerifyRoundTrip`, on by
    default): its type name must resolve back to its type, and its JSON must be the same after
    being read back and serialized again. Otherwise the commit throws, naming the JSON paths that
    change (never their values), and nothing is saved - instead of the event being dead-lettered,
    or delivered with missing values, after its transaction committed.
- `ITransactionalOutboxWriter` (in `Polochon.Persistence`): an `IOutboxWriter` that adds
  integration events to the unit of work's `DbContext` before `SaveChanges`. `UnitOfWork<TContext>`
  uses it when the module's outbox implements it, instead of publishing after the commit.
- `OutboxMessage`: an integration event read from an outbox, with a `MessageId` that stays the same
  across delivery attempts (for detecting duplicates) and its `Attempt` number.

### Changed

- **Breaking:** `IOutboxReader.DrainPendingMessagesAsync()` is replaced by
  `ReadPendingMessagesAsync()`, which returns `OutboxMessage`s instead of `IIntegrationEvent`s and
  no longer removes them on read. Each message must then be settled with `CompleteAsync()` once
  delivered, or `AbandonAsync(message, exception)` if delivery failed. Custom `IOutbox`
  implementations must implement the two new methods.
- `EventBus` now settles every message it relays: completed once delivered to every module handling
  it, abandoned with the delivery failure otherwise. With a durable outbox, an abandoned message is
  delivered again later to every destination, including those that already received it.
  `MemoryOutbox` keeps its behavior: an abandoned message is dropped, not retried.

## [0.6.0] - 2026-10-16

Minor release: new features only, no breaking change.

### Added

- `Polochon.Messaging.AzureQueue`: poison message rejection. `PersistentInboxOptions.MaxDequeueCount`
  (default 5) caps how many times a message can be received from the inbox queue. Past that, the
  message is moved to the error queue unprocessed and deleted, instead of being retried forever.
  This happens when earlier attempts never completed, e.g. a message that crashes the process or
  whose handling outlasts the visibility timeout. A handler that throws still sends the message to
  the error queue on the first attempt, as before.
- `WithInboxProcessing(InboxProcessingOptions)` and `InboxProcessingMode`: an inbox processor can
  now run in `InProcess` mode instead of polling. It reads the module's inbox once at startup, then
  only when this process's `EventBus` delivers a message into it, so a persistent inbox (e.g. Azure
  Storage Queue) costs no reads while the module is idle. Meant for modules hosted in the same
  process as every module publishing to them (a modular monolith); keep `Polling` (the default, and
  the behavior of `WithInboxProcessing(TimeSpan?)`) when other processes deliver into the inbox.
  `InboxProcessingOptions.IdleSweep` optionally reads the inbox after that long without a delivery,
  for messages that become readable again without one (e.g. after an interrupted processing attempt).
  `ModuleBase.Inbox` now raises the module's delivery signal after each write.
- On-demand inbox drain, for a module deployed on its own and started only when its inbox has
  messages (e.g. an Azure Container Apps job scaled by KEDA on the inbox queue) instead of polled by
  `WithInboxProcessing`. `ModuleBase.ProcessInboxAsync()` reads the inbox until it is empty,
  handling each message exactly like `InboxProcessor`, and returns an `InboxDrainResult` (processed
  and failed counts). `EventBus.RelayPendingMessagesAsync()` relays pending outbox messages right
  away instead of on the next bus tick. `IServiceProvider.DrainInboxAsync<TModule>()` chains both, so
  the process can stop without losing the integration events its handlers published.

## [0.5.0] - 2026-10-07

### Added

- `CommandResult.Errors`: every validation failure found when a validator rejected the command,
  filled by `CommandResultBehavior` from `MessageValidationException.Errors`, and
  `CommandResult.Failure(ResultCode, IReadOnlyList<ValidationError>)`.
- `IntegrationEventToCommandHandler.OnCommandHandledAsync` and `IntegrationEventHandlingException`
  (see Changed).
- `Polochon.FeatureManagement`: `WithFeatureManagement()` on a module builder adds
  Microsoft.FeatureManagement (`IFeatureManager`, `IVariantFeatureManager`) to the module's isolated
  container. Feature definitions are forwarded from the host's `IFeatureDefinitionProvider`, so the
  definition source (appsettings, Azure App Configuration, ...) and its plumbing stay host-side.
  Requires the host to register feature management: `services.AddPolochon().WithFeatureManagement()`,
  which reads definitions from configuration and reuses any feature management registered earlier
  (e.g. by the Azure App Configuration package) instead of registering it twice.
- `Polochon` now depends on `Microsoft.FeatureManagement`.
- New package `Polochon.FeatureManagement.Azure`: `AddAzureAppConfigurationFeatureFlags()`
  on the host builder loads feature flags from an Azure App Configuration store (endpoint + Managed
  Identity or connection string, per-environment label, optional Key Vault-backed settings) and
  refreshes them in the background. Host-level only: modules keep using `WithFeatureManagement()`.

- Telemetry, on by default in every module and exporter-agnostic (`System.Diagnostics` APIs):
  `IModuleTelemetry` (an `ActivitySource` and a `Meter` named `Polochon.Modules.{module}`), an
  activity per command and query handled plus the `polochon.message.duration` histogram, and
  `ExternalResourceProxy<TResource>` tracing calls to uninstrumented external resources as client
  activities timed in `polochon.dependency.duration`. Names are constants on `PolochonTelemetry`.
- `Polochon` now depends on `Microsoft.Extensions.Diagnostics` (`IMeterFactory`).
- New package `Polochon.Telemetry.OpenTelemetry`: `services.AddPolochon().WithOpenTelemetry()` sets up
  the host's OpenTelemetry pipeline (every module's traces and metrics, host logs, sampling, OTLP
  when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, console), and the module-level `WithOpenTelemetry()`
  exports a module's logs through it, tagged `polochon.module`.
- New package `Polochon.Telemetry.AzureMonitor`: `.WithAzureMonitor()`, chained after
  `WithOpenTelemetry()`, exports that pipeline to Application Insights, only for the signals the
  host collects and at the host's sampling rate.

### Changed

- **Breaking:** there are no commands without a result any more. `ICommand` is now an alias of
  `ICommand<CommandResult>` (instead of `ICommand<Unit>`), and `ICommandHandler<TCommand>` an alias
  of `ICommandHandler<TCommand, CommandResult>` - so a handler implementing only the one-argument
  interface is now found by the assembly scan (it was silently skipped before). The
  `IPolochonDispatcher.SendCommandAsync(ICommand)` overload returning a bare `ValueTask` was removed:
  `SendCommandAsync` always returns the command's response. Migration: return `CommandResult`
  instead of `Unit` from `ICommand` handlers and validators. Exceptions thrown while handling an
  `ICommand` are now reported as a failed `CommandResult` by `CommandResultBehavior` instead of
  propagating.
- **Breaking:** `ResultCode.IsOk` is now `Code >= 0`: zero or positive codes report a success
  (business success codes such as `ITEM_CREATED`), negative codes a failure. Migration: make every
  module failure code negative. `CommandResult.Success(ResultCode)` reports a business success
  code; `CommandResult.Success(ResultCode)` and `CommandResult.Failure(ResultCode)` throw an
  `ArgumentException` when handed a code of the wrong sign.
- `IntegrationEventToCommandHandler<TEvent, TCommand>` now awaits the mapped command's result and
  hands it to the new `protected virtual OnCommandHandledAsync`. By default, a failed result throws
  the new `IntegrationEventHandlingException`, so the event is still reported as failed (and sent to
  the error queue by the inbox processor) now that command exceptions are reported as results.

- **Breaking:** `IModularModuleBuilder<TModule>.ConfigureModule` now takes an
  `Action<IServiceCollection, TModule, IServiceProvider>`; the third argument is the host's root
  service provider. The `Action<IServiceCollection, TModule>` overload was removed.
  Migration: add a discarded third parameter, e.g. `ConfigureModule((services, module) => ...)`
  becomes `ConfigureModule((services, module, _) => ...)`. Name it instead of using `_` when the
  lambda body itself uses a `_ = ...` discard: a lone `_` lambda parameter is a real parameter.
- **Breaking:** a module only sees its own feature flags: the host's flags named
  `{module name}.{flag}` (prefix matched ignoring case), under their short name. The `inventory`
  module's `IsEnabledAsync("BulkImport")` reads the host's `inventory.BulkImport`; other modules'
  flags and unprefixed flags are invisible to it. Migration: prefix every module flag defined on the
  host (appsettings, Azure App Configuration) with the module name.
- `Polochon.Serilog`: `WithSerilog()`, host and module, now also hands every event to the other
  logging providers of its container (e.g. OpenTelemetry's), and removes Polochon's base console
  provider there, which Serilog's own console sink replaces.
