// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Events.System;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tracing;

namespace Whizbang.Core.Perspectives;

// The runner's log lines are the ones the generated runners wrote before this code moved into Whizbang.Core (#2469),
// call for call, so moving it changes no level, template or guard. Turning them into LoggerMessage delegates is its
// own change.
#pragma warning disable CA1848 // Use LoggerMessage delegates
#pragma warning disable CA1873 // Avoid potentially expensive logging argument evaluation

/// <summary>
/// The runner logic every perspective shares (#2401, #2469): reads, folds, writes, rewinds, rebuilds and snapshots a
/// perspective's rows. Each perspective's generated runner derives from it and supplies only what differs between
/// perspectives (<see cref="RunnerTraits"/>, <see cref="ApplyEventCore"/>, <see cref="CreateEmptyModel"/> and the
/// optional overrides), so a runner does not repeat this code and one copy serves every consumer.
/// </summary>
/// <typeparam name="TPerspective">The perspective class.</typeparam>
/// <typeparam name="TModel">The perspective's model (read model) type.</typeparam>
/// <remarks>
/// <para>
/// Derived only by the runners the perspective runner generator emits: it is public so those runners, compiled into the
/// consumer's assembly, can derive from it, not as an extension point for hand-written runners.
/// </para>
/// <para>
/// Unit of Work Pattern with Pure Functions:
/// - Reads events in UUID7 order (time-ordered)
/// - Applies ALL events to in-memory model using pure Apply() functions
/// - Pure functions: synchronous, deterministic, no I/O or side effects
/// - Saves model + checkpoint ONCE at batch boundary/failure/end
/// - On failure: saves checkpoint at last successful event
/// </para>
/// <para>
/// This ensures:
/// - Deterministic replay (pure functions guarantee same result)
/// - Atomic writes (model + checkpoint saved together)
/// - Partial progress on failure (checkpoint up to last success)
/// - No inline saves during event processing
/// - Compile-time purity enforcement via Roslyn analyzer
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseEntryPointTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseLiveApplyTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseReplayTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerGeneratedSizeTests.cs:ASecondPerspective_AddsOnlyItsOwnRunner_NoRunnerBaseIsGeneratedAsync</tests>
public abstract partial class PerspectiveRunnerBase<TPerspective, TModel> : IPerspectiveRunner, IPerspectiveStreamFold<TModel>
    where TPerspective : class
    where TModel : class {
  /// <summary>
  /// What a perspective's runner fixes at generation time: the facts the shared logic branches on. Each generated
  /// runner holds one, built from its perspective's declarations.
  /// </summary>
  protected sealed class RunnerTraits {
    /// <summary>The event types the perspective folds, the list every read of its streams asks for.</summary>
    public required global::System.Type[] EventTypes { get; init; }

    /// <summary>
    /// The perspective's CLR type name, which the missing-row probe asks the archived-row policy registry under (#1739).
    /// </summary>
    public required string ArchivedStreamRowsName { get; init; }

    /// <summary>
    /// The model's [InheritScope] OnCreate fields. Defaults to every field (All), so creation records ownership.
    /// </summary>
    public global::Whizbang.Core.Lenses.ScopeFields InheritScopeOnCreate { get; init; } = global::Whizbang.Core.Lenses.ScopeFields.All;

    /// <summary>The model's [InheritScope] Always fields. Defaults to none (0), so scope is set once, at creation.</summary>
    public global::Whizbang.Core.Lenses.ScopeFields InheritScopeAlways { get; init; }

    /// <summary>
    /// True when the perspective applies at least one [Ephemeral] event (its streams are ephemeral). Gates the rewind
    /// fallback: an ephemeral stream's consumed bodies are reaped, so a full replay-from-zero would read reaped/absent
    /// bodies and silently corrupt the model. Also selects the ephemeral snapshot cadence.
    /// </summary>
    public bool IsEphemeral { get; init; }

    /// <summary>
    /// False for a perspective that applies only ephemeral events and does not opt in with [KeepEphemeralRewindFloor]
    /// (#2295). It keeps no rewind floor: the runner is given no snapshot store, so it writes no snapshot, live or
    /// bootstrapped, and a late event that would need a floor is dropped as an ephemeral one is.
    /// </summary>
    public bool KeepsRewindFloor { get; init; } = true;

    /// <summary>
    /// True for a perspective that applies both ephemeral and durable events (#2463). Beside its floor, the reap-boundary
    /// snapshot that only the reap moves, it keeps one tip snapshot that its live and rewind cadences write and that never
    /// counts as a reap floor, so a rewind of it starts near the tip instead of replaying every durable event since the
    /// last reap boundary.
    /// </summary>
    /// <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
    public bool KeepsTipSnapshot { get; init; }

    /// <summary>
    /// True for a perspective marked [OverwriteOnly] (#1869), whose every Apply builds the row from its event alone, so a
    /// rewind applies only the stream's last event (_replayLastEventOnlyAsync).
    /// </summary>
    public bool IsOverwriteOnly { get; init; }

    /// <summary>True when the perspective implements IPerspectiveScopeFor and decides the scope an IScopeEvent sets.</summary>
    public bool HasScopeInterface { get; init; }

    /// <summary>
    /// True when the write strips the model's promoted fields in place (a Split class model that cannot be copied), so
    /// its snapshot is serialized before the write (issue #983).
    /// </summary>
    public bool SnapshotsBeforeWrite { get; init; }

    /// <summary>
    /// True when the stream can have a deleted record and no live one (#3063): an Apply can return an action, or the model
    /// declares a pre-upgrade deletion marker. Only then does a batch whose stream has no live record ask for its most
    /// recent deleted record, so a perspective that never deletes pays nothing.
    /// </summary>
    public bool KeepsLives { get; init; }
  }

  /// <inheritdoc/>
  public Type PerspectiveType => typeof(TPerspective);

  private readonly RunnerTraits _traits;

  /// <summary>
  /// The event types this perspective folds. The resurrection-on-wake probe asks the event store
  /// about these only (issue #696): history of other contracts on a shared stream is not a reaped
  /// row. Same list the polymorphic reads use.
  /// </summary>
  private readonly global::System.Type[] _handledEventTypes;

  /// <summary>
  /// Applies <paramref name="event"/> to <paramref name="currentModel"/> through the interface that lists the event:
  /// the perspective's generated, AOT-compatible switch (no reflection). Returns the model and the action the Apply
  /// asked for.
  /// </summary>
  [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Overridden only by generated C# runners, whose Apply dispatch names the event @event (#2469)")]
  protected abstract (TModel?, global::Whizbang.Core.Perspectives.ModelAction) ApplyEventCore(
      TPerspective perspective,
      TModel? currentModel,
      IEvent @event);

  /// <summary>
  /// Creates an empty model for a new stream.
  /// Initializes the model with the stream ID set to the stream key property.
  /// Direct construction (no Activator, no reflection): the initializer is
  /// computed at generation time from the model's shape, so strongly-typed
  /// stream ids construct through their From(Guid) factory and required
  /// members are explicitly initialized. AOT-safe.
  /// </summary>
  protected abstract TModel CreateEmptyModel(Guid streamId);

  /// <summary>True for an event whose Apply can do nothing but purge the row (#1151). None by default.</summary>
  [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Overridden only by generated C# runners, whose Apply dispatch names the event @event (#2469)")]
  protected virtual bool IsUnconditionalPurge(global::Whizbang.Core.IEvent @event) => false;

  /// <summary>
  /// True for an event whose Apply can do nothing but leave the row as it is (#3447). None by default. An Apply that only
  /// sometimes returns no change is not one: what it decides depends on the row, so the row must record its event.
  /// </summary>
  [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Overridden only by generated C# runners, whose Apply dispatch names the event @event (#2469)")]
  protected virtual bool NeverChangesTheRow(global::Whizbang.Core.IEvent @event) => false;

  /// <summary>
  /// True for an event whose Apply returns the model, the only kind that can decide the row alone (#1869). An Apply that
  /// returns an action or an ApplyResult can purge, and a stream holding such an event is replayed in full. None by
  /// default.
  /// </summary>
  [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Overridden only by generated C# runners, whose Apply dispatch names the event @event (#2469)")]
  protected virtual bool DecidesTheRowAlone(global::Whizbang.Core.IEvent @event) => false;

  /// <summary>
  /// The physical column values of <paramref name="model"/>, keyed by column name, for a model with [PhysicalField] or
  /// [VectorField] properties; null for a model with none, which is written without them. Vector fields are converted
  /// from float[] to Pgvector.Vector at generation time (no reflection).
  /// </summary>
  protected virtual global::System.Collections.Generic.Dictionary<string, object?>? PhysicalFieldValues(TModel model) => null;

  /// <summary>
  /// The model as its document is written: for a Split model, with its promoted fields stripped (their values live only
  /// in their columns); the model itself for every other one. Called only when <see cref="PhysicalFieldValues"/> is not
  /// null, after the values are taken.
  /// </summary>
  protected virtual TModel StripPhysicalFields(TModel model) => model;

  private readonly IServiceProvider _serviceProvider;
  private readonly global::Whizbang.Core.DataProtection.ProtectedPayloadLeases _protectedPayloads;
  // The clock the PERF line measures a write with: the host's, else the system's (a stopwatch, as before #2469).
  private readonly TimeProvider _timeProvider;
  private readonly ILogger _logger;
  private readonly IEventStore _eventStore;
  private readonly IPerspectiveStore<TModel> _perspectiveStore;
  private readonly IServiceScopeFactory _scopeFactory;
  private readonly IOptionsMonitor<TracingOptions>? _tracingOptions;
  private readonly IPerspectiveSnapshotStore? _snapshotStore;
  private readonly IOptions<PerspectiveSnapshotOptions>? _snapshotOptions;
  // Closes the rewind-vs-live race window where same-pod Apply paths race on
  // wh_per_* row writes. See IPerspectiveApplyCoordinator for the full rationale
  // and the production bulk-import 4-lost-increments incident that motivated it.
  private readonly global::Whizbang.Core.Perspectives.IPerspectiveApplyCoordinator? _applyCoordinator;
  // Optional: folds collective events back into replay/rebuild so their set-based mutations survive a rebuild.
  // Null when no driver registered it (or the model has no [CollectiveApplyFor] handler) - then the runner
  // behaves exactly as before. See ICollectiveReplayApplier.
  private readonly global::Whizbang.Core.Perspectives.ICollectiveReplayApplier? _collectiveReplayApplier;
  // Events folded since each stream's last snapshot, per stream: one runner prepares many pairs of a batch (#2246), and
  // a single count added one stream's events to another's and snapshotted the wrong stream at the wrong time. #3360: a
  // runner lives for one drain, so the count that holds the interval is the one stored with the row. This one keeps a
  // snapshot deferred after the row's write due for the runner's next batch, and counts for a store that keeps no metadata.
  private readonly global::System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _eventsSinceLastSnapshot = new();

  /// <summary>
  /// The events applied to the stream since its newest snapshot (#3360), as the row a batch folds onto records it: the row
  /// was read for the apply, so knowing the count costs no read. A row that records none (one an earlier release wrote, or
  /// one written while snapshots were off) counts from zero, so a stream is never found overdue: at most one snapshot is
  /// written per interval of events applied, whatever the streams' history.
  /// </summary>
  private int _eventsSinceSnapshot(Guid streamId, global::Whizbang.Core.Lenses.PerspectiveMetadata? metadata) =>
      Math.Max(metadata?.EventsSinceSnapshot ?? 0, _eventsSinceLastSnapshot.GetValueOrDefault(streamId));

  /// <summary>Whether the perspective takes snapshots: it has a store for them and they are enabled.</summary>
  private bool _takesSnapshots() => _snapshotStore is not null && _snapshotOptions?.Value.Enabled == true;

  /// <summary>
  /// The services a perspective's runner works with, which its generated constructor receives from DI and hands to the
  /// base in one piece: the five every runner needs, and the optional ones, which default to none.
  /// </summary>
  protected sealed class RunnerDependencies(
      IServiceProvider serviceProvider,
      ILogger logger,
      IEventStore eventStore,
      IPerspectiveStore<TModel> perspectiveStore,
      IServiceScopeFactory scopeFactory) {
    /// <summary>The provider the runner resolves its perspective and optional collaborators from.</summary>
    public IServiceProvider ServiceProvider { get; } = serviceProvider;

    /// <summary>The runner's logger.</summary>
    public ILogger Logger { get; } = logger;

    /// <summary>The event store the runner reads the perspective's streams from.</summary>
    public IEventStore EventStore { get; } = eventStore;

    /// <summary>The store of the perspective's rows.</summary>
    public IPerspectiveStore<TModel> PerspectiveStore { get; } = perspectiveStore;

    /// <summary>Creates the scopes the lifecycle stages run in.</summary>
    public IServiceScopeFactory ScopeFactory { get; } = scopeFactory;

    /// <summary>The tracing options, or none.</summary>
    public IOptionsMonitor<TracingOptions>? TracingOptions { get; init; }

    /// <summary>The snapshot store, or none.</summary>
    public IPerspectiveSnapshotStore? SnapshotStore { get; init; }

    /// <summary>The snapshot options, or none.</summary>
    public IOptions<PerspectiveSnapshotOptions>? SnapshotOptions { get; init; }

    /// <summary>The same-pod apply coordinator, or none.</summary>
    public global::Whizbang.Core.Perspectives.IPerspectiveApplyCoordinator? ApplyCoordinator { get; init; }

    /// <summary>The applier that folds collective events into a replay, or none.</summary>
    public global::Whizbang.Core.Perspectives.ICollectiveReplayApplier? CollectiveReplayApplier { get; init; }
  }

  /// <summary>
  /// Creates the runner of one perspective, with that perspective's <paramref name="traits"/> and the
  /// <paramref name="dependencies"/> its generated constructor received.
  /// </summary>
  protected PerspectiveRunnerBase(RunnerTraits traits, RunnerDependencies dependencies) {
    ArgumentNullException.ThrowIfNull(traits);
    ArgumentNullException.ThrowIfNull(dependencies);
    _traits = traits;
    _handledEventTypes = traits.EventTypes;
    ArgumentNullException.ThrowIfNull(dependencies.ServiceProvider);
    _serviceProvider = dependencies.ServiceProvider;
    // #2918: the flow that resolves a runner applies, snapshots and saves its models; their protected members are sealed
    // and opened with the service's keys, whoever drives the runner (the drain, a rebuild, a rewind, maintenance).
    _protectedPayloads = global::Whizbang.Core.DataProtection.ProtectedPayloadLeases.From(_serviceProvider);
    global::Whizbang.Core.DataProtection.ProtectedDocuments.Use(_protectedPayloads);
    _timeProvider = _serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
    ArgumentNullException.ThrowIfNull(dependencies.Logger);
    _logger = dependencies.Logger;
    ArgumentNullException.ThrowIfNull(dependencies.EventStore);
    _eventStore = dependencies.EventStore;
    ArgumentNullException.ThrowIfNull(dependencies.PerspectiveStore);
    _perspectiveStore = dependencies.PerspectiveStore;
    ArgumentNullException.ThrowIfNull(dependencies.ScopeFactory);
    _scopeFactory = dependencies.ScopeFactory;
    _tracingOptions = dependencies.TracingOptions;
    // #2295: a perspective that keeps no rewind floor takes no snapshots and restores from none.
    // The framework's null default (IsConfigured false) is no store: a rewind asking it for a floor threw, so a service
    // with no snapshot store failed every rewind its drain path ran (#2366).
    _snapshotStore = traits.KeepsRewindFloor && dependencies.SnapshotStore is { IsConfigured: true } ? dependencies.SnapshotStore : null;
    _snapshotOptions = dependencies.SnapshotOptions;
    _applyCoordinator = dependencies.ApplyCoordinator;
    _collectiveReplayApplier = dependencies.CollectiveReplayApplier;
  }

  /// <inheritdoc/>
  public async Task<PerspectiveCursorCompletion> RunAsync(
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      CancellationToken cancellationToken = default) {

    var events = await ReadEventsAsync(streamId, lastProcessedEventId, cancellationToken);

    // Delegate to RunWithEventsAsync
    return await RunWithEventsAsync(streamId, perspectiveName, lastProcessedEventId, events!, cancellationToken);
  }

  /// <summary>
  /// The read <see cref="RunAsync"/> makes before it applies: the stream's events after the cursor, of the types this
  /// perspective folds. A set-based batch reads a claimed pair's events through it, then prepares them (#2246).
  /// </summary>
  public async Task<IReadOnlyList<MessageEnvelope<IEvent>>?> ReadEventsAsync(
      Guid streamId,
      Guid? lastProcessedEventId,
      CancellationToken cancellationToken = default) {

    // Build event types list for polymorphic deserialization
    var eventTypes = _handledEventTypes;

    // Read events from event store
    var events = new List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>();
    await foreach (var envelope in _eventStore.ReadPolymorphicAsync(
        streamId, lastProcessedEventId, eventTypes, cancellationToken)) {
      events.Add(envelope);
    }
    return events;
  }

  /// <summary>
  /// The events <see cref="ReadEventsAsync"/> would read, selected from a stream's events a claimed set-based batch read
  /// once for all its pairs (#2246): the ones of the types this perspective folds, in the order they came.
  /// </summary>
  public global::System.Collections.Generic.IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>? SelectEvents(
      global::System.Collections.Generic.IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> streamEvents) {
    return [.. streamEvents.Where(envelope => global::System.Array.IndexOf(_handledEventTypes, envelope.Payload.GetType()) >= 0)];
  }

  /// <summary>
  /// Rebuild-only replay that honors re-key upcasters. Reads the physical stream's events
  /// (upcasted on the polymorphic read seam), partitions them by the row each folds onto
  /// (<see cref="global::Whizbang.Core.Perspectives.RebuildRowRouting"/>), and applies each partition onto its own
  /// row via <see cref="RunWithEventsAsync"/>, a re-keyed one via <see cref="RunRekeyedRowAsync"/>. Only an
  /// event an upcaster re-keyed (<see cref="global::Whizbang.Core.Messaging.EventRekeys"/>) leaves
  /// the physical stream; an event whose payload merely names another stream stays on the stream it is
  /// stored on, as live apply and the rewind keep it (#1798). Returns
  /// one completion per target stream. When no upcaster re-keys, every event maps to
  /// <paramref name="physicalStreamId"/> - a single partition that is byte-for-byte the old
  /// rebuild path. The live drain (<see cref="RunAsync"/>/<see cref="RunWithEventsAsync"/>) is
  /// never routed through here.
  /// </summary>
  public async Task<IReadOnlyList<PerspectiveCursorCompletion>> RunRebuildAsync(
      Guid physicalStreamId,
      string perspectiveName,
      CancellationToken cancellationToken = default) {

    var eventTypes = _handledEventTypes;

    // Read + upcast the physical stream's events (the decorator applies upcasters on this seam).
    var events = new List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>();
    await foreach (var envelope in _eventStore.ReadPolymorphicAsync(
        physicalStreamId, null, eventTypes, cancellationToken)) {
      events.Add(envelope);
    }
    return await RunRebuildWithEventsAsync(physicalStreamId, perspectiveName, events, cancellationToken: cancellationToken);
  }

  /// <summary>
  /// <see cref="RunWithEventsAsync"/> for one row of a rebuild, its first attempt reading the row, its purge marker and its
  /// commit sequence from the batch's reads (#2513). A retry after the row moved reads the row as it is now: the batch's
  /// read is older than the move.
  /// </summary>
  private async Task<PerspectiveCursorCompletion> _runRebuildPartitionAsync(
      Guid streamId,
      string perspectiveName,
      IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> events,
      global::Whizbang.Core.Perspectives.IPerspectiveBatchState? batchState,
      CancellationToken cancellationToken) {
    await using IAsyncDisposable? __applyLock = _applyCoordinator is null
        ? null
        : await _applyCoordinator.AcquireAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false);
    return await _runWithEventsLockedAsync(
        streamId, perspectiveName, null, events, new ApplyPass(FirePreLifecycle: true, [], batchState), cancellationToken);
  }

  /// <summary>
  /// The events <see cref="RunRebuildAsync"/> reads, for many streams with one read of the event store (#2513): each
  /// stream from its start, of the types this perspective folds, through the same decorated store, so upcasting applies
  /// as it does to the per-stream read. Null when the store does not read streams in batches, or cannot read this batch
  /// as the per-stream read would.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#batched-reads</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseEntryPointTests.cs:ReadRebuildEventsAsync_ReadsEveryStreamFromItsStart_WithOneReadOfTheTypesThePerspectiveFoldsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseEntryPointTests.cs:ReadRebuildEventsAsync_OverAStoreThatReadsNoStreamsInBatches_ReturnsNullAsync</tests>
  public Task<global::System.Collections.Generic.IReadOnlyDictionary<Guid, global::System.Collections.Generic.IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>>?> ReadRebuildEventsAsync(
      global::System.Collections.Generic.IReadOnlyList<Guid> physicalStreamIds,
      CancellationToken cancellationToken = default) =>
    _eventStore.ReadPolymorphicManyAsync([.. physicalStreamIds.Select(id => (id, (Guid?)null))], _handledEventTypes, cancellationToken);

  /// <summary>
  /// <see cref="RunRebuildAsync"/> from the stream's events already read (#2513): the partition and folds that follow
  /// the read, which <see cref="RunRebuildAsync"/> runs on the events it reads.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#batched-reads</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseEntryPointTests.cs:RunRebuildWithEventsAsync_FoldsTheEventsItIsGiven_AndReadsNothingOfTheStreamAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseEntryPointTests.cs:RunRebuildWithEventsAsync_OfNoEvents_ReportsOneUntouchedCompletionAsync</tests>
  public async Task<IReadOnlyList<PerspectiveCursorCompletion>> RunRebuildWithEventsAsync(
      Guid physicalStreamId,
      string perspectiveName,
      IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> events,
      global::Whizbang.Core.Perspectives.IPerspectiveBatchState? batchState = null,
      CancellationToken cancellationToken = default) {

    // Every path keys a row by the stream an event is stored on; only a genuine re-key, an upcaster that moved the
    // event's [StreamId] as it was read, routes it elsewhere (#1798). The routing and the merge of a re-keyed row are
    // the shared RebuildRowRouting's, so every runner decides them the same way.
    var partitions = global::Whizbang.Core.Perspectives.RebuildRowRouting.Partition(physicalStreamId, events);

    // A re-keyed row is folded from its own stream and every source re-keyed onto it (#1820). Inside a rebuild run
    // the run collects the sources and folds the row once it has read them all; called on its own, this stream is
    // the only source known.
    var ledger = global::Whizbang.Core.Perspectives.RebuildRekeyLedger.Current;
    var completions = new List<PerspectiveCursorCompletion>(partitions.Count);
    foreach (var partition in partitions) {
      if (!partition.IsRekeyed) {
        completions.Add(await _runRebuildPartitionAsync(partition.Row, perspectiveName, partition.Events, batchState, cancellationToken));
      } else if (ledger is not null) {
        ledger.Add(partition);
      } else {
        completions.Add(await RunRekeyedRowAsync(partition.Row, perspectiveName, [partition.Events], cancellationToken));
      }
    }

    // No events, or every one re-keyed onto a row the run folds later: a single no-op completion for the physical
    // stream keeps the rebuilder's one-completion-per-stream contract.
    if (completions.Count == 0) {
      return [
        new PerspectiveCursorCompletion {
          StreamId = physicalStreamId,
          PerspectiveName = perspectiveName,
          PerspectiveType = typeof(TPerspective),
          LastEventId = Guid.Empty,
          Status = PerspectiveProcessingStatus.None,
          RowChanged = false,  // no events folded onto a row here, so no row was touched
        }
      ];
    }
    return completions;
  }

  /// <summary>
  /// Rebuilds a stream archived through a prefix without reading the archive (#1931): restores the stream's newest
  /// snapshot and replays the hot events after it, through the rewind's replay. Null when there is no snapshot store, no
  /// snapshot, or one this build cannot read, so the rebuild skips the stream. The newest snapshot is live after a prefix
  /// archive (which refuses to reach it) and, after a NewGeneration append (#1734), when it sits at the archive's last
  /// version; one strictly inside the archive is not, and the stream is skipped.
  /// </summary>
  public async Task<IReadOnlyList<PerspectiveCursorCompletion>?> RunRebuildFromLatestSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      CancellationToken cancellationToken = default) {
    if (_snapshotStore is null) {
      return null;
    }
    // #1963: the newest snapshot with its collectives mark, so the replay folds exactly the collectives past it.
    // #1734: only a live snapshot (no archived event after it) can start a rebuild that reads no archived data.
    var latest = await _snapshotStore.GetLatestSnapshotFloorAsync(streamId, perspectiveName, cancellationToken);
    if (latest?.IsLive != true) {
      return null;
    }
    var snapshotModel = await _fromSnapshotJsonAsync(latest.SnapshotData, cancellationToken);
    if (snapshotModel is null) {
      return null;
    }

    // The replay assumes the apply lock is held, as the rewind's caller holds it.
    await using IAsyncDisposable? __applyLock = _applyCoordinator is null
        ? null
        : await _applyCoordinator.AcquireAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false);
    var completion = await _replayCheckedAsync(
        streamId, perspectiveName, snapshotModel, latest.SnapshotData,
        new ReplayFrom(latest.SnapshotEventId, ReadThroughArchiveAfterVersion: null, latest.CollectivesThroughSequence) {
          StampMark = latest.StampMark,
        }, cancellationToken);
    return [completion];
  }

  /// <summary>
  /// Folds a row that receives re-keyed events (#1820): reads the row's own stream (upcasted), keeps the events no
  /// upcaster moved away, merges them with every re-keyed source in commit order and folds the result from an empty
  /// model, through the same <see cref="RunWithEventsAsync"/> every other path uses.
  /// </summary>
  public async Task<PerspectiveCursorCompletion> RunRekeyedRowAsync(
      Guid rowStreamId,
      string perspectiveName,
      IReadOnlyList<IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>> rekeyedSources,
      CancellationToken cancellationToken = default) {

    var eventTypes = _handledEventTypes;

    var own = new List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>();
    await foreach (var envelope in _eventStore.ReadPolymorphicAsync(rowStreamId, null, eventTypes, cancellationToken)) {
      own.Add(envelope);
    }
    var sources = new List<IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>>(rekeyedSources.Count + 1) {
      global::Whizbang.Core.Perspectives.RebuildRowRouting.StaysOn(rowStreamId, own)
    };
    sources.AddRange(rekeyedSources);
    return await RunWithEventsAsync(
        rowStreamId, perspectiveName, null,
        global::Whizbang.Core.Perspectives.RebuildRowRouting.Merge(sources, await _streamOrderRuleAsync(cancellationToken)), cancellationToken);
  }

  /// <inheritdoc/>
  public async Task<PerspectiveCursorCompletion> RunWithEventsAsync(
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      CancellationToken cancellationToken = default) {

    // Same-pod Apply serialization (rewind-vs-live race fix). The await-using
    // null-pattern is no-op when the coordinator isn't registered - preserves
    // the existing optional-DI contract for hosts that haven't wired Whizbang's
    // core registrations yet.
    await using IAsyncDisposable? __applyLock = _applyCoordinator is null
        ? null
        : await _applyCoordinator.AcquireAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false);

    return await _runWithEventsLockedAsync(
        streamId, perspectiveName, lastProcessedEventId, events, new ApplyPass(FirePreLifecycle: true, [], BatchState: null), cancellationToken);
  }

  /// <summary>
  /// The per-pair path, ASSUMING the apply lock is already held. Two callers: <see cref="RunWithEventsAsync"/>, which
  /// takes the lock, and <see cref="CompleteAsync"/>, whose caller holds the locks of its whole batch (#2246).
  /// </summary>
  /// <param name="pass">How the apply runs: whether the pre-perspective stages fire, the detached stages already started,
  /// and the batch's reads (<see cref="ApplyPass"/>).</param>
  private async Task<PerspectiveCursorCompletion> _runWithEventsLockedAsync(
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      ApplyPass pass,
      CancellationToken cancellationToken) {

    events = await _orderForApplyAsync(events, cancellationToken);

    // Lost-update guard (issue #928). The apply reads the row, folds the batch in memory and writes the
    // whole row back; a writer that commits in between (a collective apply, a second apply of this
    // stream) used to be overwritten silently. The write now lands only on the row version this attempt
    // read, and a store that sees the row moved refuses it with PerspectiveRowConflictException: re-read,
    // re-fold, write again. Bounded, because a row that moves under every attempt is a failure to report,
    // not a loop to spin in. Detached lifecycle tasks one attempt started are awaited by the attempt that
    // completes, so none is left unobserved.
    // <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
    // A conflict is retried until the last attempt, whose conflict the filter logs and declines, so it propagates as
    // thrown (#2469).
    var attempt = 0;
    while (true) {
      attempt++;
      try {
        // Only the first attempt reads from a batch's reads (#2513): a retry follows a row that moved after them.
        return await _runWithEventsAttemptAsync(
            streamId, perspectiveName, lastProcessedEventId, events,
            attempt == 1 ? pass : pass with { FirePreLifecycle = false, BatchState = null }, cancellationToken);
      } catch (global::Whizbang.Core.Perspectives.PerspectiveRowConflictException conflict)
          when (_retriesApplyConflict(conflict, perspectiveName, streamId, attempt)) {
        // Re-read and re-apply onto the moved row.
      }
    }
  }

  /// <summary>
  /// Whether a live apply whose write was refused because the row moved runs again (#928): true, logged at Debug, until
  /// the last attempt; then false, logged at Warning, and the conflict propagates to the worker's failure path.
  /// </summary>
  private bool _retriesApplyConflict(
      global::Whizbang.Core.Perspectives.PerspectiveRowConflictException conflict, string perspectiveName, Guid streamId, int attempt) {
    if (attempt < MAX_ROW_CONFLICT_ATTEMPTS) {
      _logger.LogDebug(
          conflict,
          "Row for {PerspectiveName} stream {StreamId} changed after it was read (attempt {Attempt} of {MaxAttempts}); re-reading and re-applying",
          perspectiveName,
          streamId,
          attempt,
          MAX_ROW_CONFLICT_ATTEMPTS
      );
      return true;
    }
    _logger.LogWarning(
        conflict,
        "Row for {PerspectiveName} stream {StreamId} changed under each of {MaxAttempts} apply attempts; giving up so the batch is retried through the failure path. Nothing stale was written",
        perspectiveName,
        streamId,
        MAX_ROW_CONFLICT_ATTEMPTS
    );
    return false;
  }

  /// <summary>
  /// Ordering invariant, at the apply boundary. A rebuild folds the whole stream it read, so it takes the replay
  /// order the rewind uses (origin, then stream version, then commit, then id; #1352): sorting it by id applied a
  /// stream's first committed event last whenever that event carried the highest id, and checkpointed on it (#1331).
  /// The live drain applies the stream in its stream order, the version each event carries (#2551), never by id.
  /// </summary>
  private async ValueTask<IReadOnlyList<MessageEnvelope<IEvent>>> _orderForApplyAsync(
      IReadOnlyList<MessageEnvelope<IEvent>> events, CancellationToken cancellationToken) {
    if (events.Count > 1) {
      events = global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current is global::Whizbang.Core.Messaging.ProcessingMode.Rebuild
          ? global::Whizbang.Core.Perspectives.ReplayEventOrder.Order(events, await _streamOrderRuleAsync(cancellationToken))
          : global::Whizbang.Core.Messaging.StreamOrder.InStreamOrder(events);
    }
    return events;
  }

  /// <summary>
  /// The stream order rule in force for this service's store (#2994), asked once per replay. A host with no source has
  /// no earlier release sharing its store, and takes the accepted rule.
  /// </summary>
  private ValueTask<global::Whizbang.Core.Perspectives.StreamOrderRule> _streamOrderRuleAsync(CancellationToken cancellationToken) =>
    global::Whizbang.Core.Perspectives.StreamOrderRules.InForceAsync(_serviceProvider, cancellationToken);

  /// <summary>
  /// How many times one batch is re-read and re-applied when its write is refused because the row moved.
  /// </summary>
  private const int MAX_ROW_CONFLICT_ATTEMPTS = 5;

  /// <summary>
  /// How many catch-up passes a rewind makes over events appended while it applies, before it stops and leaves the
  /// rest to the next claim (v0.688).
  /// </summary>
  private const int MAX_REWIND_CATCH_UP_ITERATIONS = 100;

  /// <summary>
  /// One read-fold-write attempt of <see cref="RunWithEventsAsync"/>. Throws
  /// <see cref="global::Whizbang.Core.Perspectives.PerspectiveRowConflictException"/> when the write is refused;
  /// the caller re-runs it. The pre-perspective lifecycle stages fire on the first attempt only: they announce
  /// the batch, and a retry re-folds the same batch.
  /// </summary>
  /// <remarks>
  /// Built from the same pieces as the set-based split (#2246): <see cref="_readBatchAsync"/> and
  /// <see cref="_foldAsync"/> are what <see cref="PrepareAsync"/> runs, <see cref="_finishApplyAsync"/> is what
  /// <see cref="CompleteAsync"/> runs, and only the write between them differs.
  /// </remarks>
  private async Task<PerspectiveCursorCompletion> _runWithEventsAttemptAsync(
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      ApplyPass pass,
      CancellationToken cancellationToken) {

    var read = await _readBatchAsync(
        new BatchRequest(streamId, perspectiveName, lastProcessedEventId, events, pass.BackgroundTasks, Preparing: false, pass.BatchState),
        cancellationToken);
    if (read.Completion is { } decided) {
      return decided;
    }
    var state = read.State!;

    try {
      await _foldAsync(state, pass.FirePreLifecycle, cancellationToken);
      var rowChanged = false;  // True once this batch actually wrote or purged the row
      if (state.EventsProcessed > 0) {
        await _beginRowWriteAsync(state, cancellationToken);
        rowChanged = await _writeRowAsync(state, cancellationToken);
      }
      return await _finishApplyAsync(state, rowChanged, cancellationToken);
    } catch (Exception ex) when (ex is not (global::Whizbang.Core.Perspectives.PerspectiveRowConflictException
        or global::Whizbang.Core.Perspectives.PerspectiveCursorMovedException)) {
      // A refused write (the row moved) is not a partial failure: nothing was written and the caller re-runs
      // the whole batch onto the moved row, so it passes straight through. Nor is a strict write the cursor fence stopped
      // (#2788): it wrote nothing, and saving its fold as partial progress would stamp the row with events never written,
      // which the idempotency filter would then drop for good (#2805); the worker redoes them.
      await _savePartialProgressAsync(state, ex, cancellationToken);
      // Re-throw - let PerspectiveWorker catch and convert to failure
      throw;
    }
  }

  /// <summary>
  /// The first half of a set-based write (#2246): the read and the fold <see cref="RunWithEventsAsync"/> makes, with
  /// the row write prepared for the batch's write sink instead of made. The caller holds the pair's apply lock until
  /// <see cref="CompleteAsync"/> returns (<see cref="global::Whizbang.Core.Perspectives.PerspectiveApplyLockSet"/>), so
  /// this takes none.
  /// </summary>
  /// <remarks>
  /// A pair the batch write does not take is handed back with a reason, before anything is folded where the reason is
  /// known from the read (a rewind, an evicted or purged row), so the per-pair path that completes it fires the
  /// pre-perspective stages once. A purge records its marker here, before the batch removes the row, as the per-pair
  /// purge does.
  /// </remarks>
  /// <docs>fundamentals/perspectives/write-modes#prepare-and-commit</docs>
  public async Task<PreparedPerspectiveApply> PrepareAsync(
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      global::Whizbang.Core.Perspectives.IPerspectiveBatchState? batchState,
      CancellationToken cancellationToken = default) {

    events = await _orderForApplyAsync(events, cancellationToken);
    var read = await _readBatchAsync(
        new BatchRequest(streamId, perspectiveName, lastProcessedEventId, events, [], Preparing: true, batchState), cancellationToken);
    if (read.State is null) {
      return new Prepared(this, streamId, perspectiveName, lastProcessedEventId, events, null, read.PerPair, null, read.Completion);
    }
    var state = read.State;

    try {
      await _foldAsync(state, firePreLifecycle: true, cancellationToken);
      global::Whizbang.Core.Perspectives.PendingPerspectiveWrite? write = null;
      HeldRow? heldRow = null;
      if (state.EventsProcessed > 0) {
        await _beginRowWriteAsync(state, cancellationToken);
        if (state.RowWrite == RowWriteKind.Purge) {
          write = _perspectiveStore.PreparePurge(streamId);
          if (write is not null) {
            // Record the purge FIRST, then let the batch remove the row (as the per-pair purge does).
            await _markPurgedAsync(streamId, perspectiveName, state.PurgeEventId, cancellationToken);
          }
        } else if (state.RowWrite == RowWriteKind.Upsert) {
          (write, heldRow) = await _prepareUpsertAsync(state, cancellationToken);
        } else if (state.RowWrite == RowWriteKind.RemoveStale) {
          // #3081: a rebuild's fold produced no model over a stored row; the row goes, with no purge marker.
          write = _perspectiveStore.PreparePurge(streamId);
        }
        if (write is null && state.RowWrite != RowWriteKind.None) {
          // The store cannot write this row set-based: the per-pair path writes it, re-reading the row, so nothing
          // prepared here is kept but the detached stages already started.
          state.DisposeSnapshots();
          return new Prepared(
              this, streamId, perspectiveName, lastProcessedEventId, events, null,
              global::Whizbang.Core.Perspectives.PerspectivePerPairReason.WriteNotPreparable, state, null);
        }
      }
      return new Prepared(
          this, streamId, perspectiveName, lastProcessedEventId, events, write,
          global::Whizbang.Core.Perspectives.PerspectivePerPairReason.None, state, null) { Held = heldRow };
    } catch (Exception ex) when (ex is not global::Whizbang.Core.Perspectives.PerspectiveRowConflictException) {
      await _savePartialProgressAsync(state, ex, cancellationToken);
      throw;
    }
  }

  /// <summary>
  /// The second half of a set-based write (#2246): given the outcome of the write <see cref="PrepareAsync"/> prepared,
  /// does what follows the write on the per-pair path and returns the same completion. The caller still holds the
  /// pair's apply lock, so this takes none, and a pair it reruns goes through the lock-free per-pair core.
  /// </summary>
  /// <remarks>
  /// Written finishes the pair. Refused is the per-pair path's refused write, which rewinds the stream (#1608). A
  /// conflict reruns the batch on the moved row with the per-pair retries, and a row the database rejected reruns it
  /// per-pair too, where it fails exactly as it would have (or takes the store's fallback write).
  /// </remarks>
  /// <docs>fundamentals/perspectives/write-modes#prepare-and-commit</docs>
  public async Task<PerspectiveCursorCompletion> CompleteAsync(
      PreparedPerspectiveApply prepared,
      global::Whizbang.Core.Perspectives.PerspectiveWriteOutcome? outcome,
      CancellationToken cancellationToken = default) {

    ArgumentNullException.ThrowIfNull(prepared);
    if (prepared is not Prepared mine || !ReferenceEquals(mine.Runner, this)) {
      throw new ArgumentException(
          "A prepared perspective apply is completed by the runner that prepared it.", nameof(prepared));
    }
    if (mine.Decided is { } decided) {
      return decided;
    }
    var state = mine.State;
    if (mine.RunsPerPair) {
      // A pair handed back before its fold has fired nothing yet; one handed back after it has fired its
      // pre-perspective stages, and its detached ones are still to be awaited.
      return await _runWithEventsLockedAsync(
          mine.StreamId, mine.PerspectiveName, mine.LastProcessedEventId, mine.Events,
          new ApplyPass(FirePreLifecycle: state is null, state?.BackgroundTasks ?? [], BatchState: null), cancellationToken);
    }
    if (mine.Write is not null && outcome is null) {
      throw new ArgumentNullException(nameof(outcome), "A prepared write is completed with the outcome of its write.");
    }
    var status = mine.Write is null ? (global::Whizbang.Core.Perspectives.PerspectiveWriteStatus?)null : outcome!.Value.Status;
    if (status == global::Whizbang.Core.Perspectives.PerspectiveWriteStatus.Fenced) {
      // #2556: the partition's ownership moved on, so nothing was written; the apply ends without finishing and the
      // current owner replays the stream. Never re-run per pair: that write would be fenced too.
      state!.DisposeSnapshots();
      throw new global::Whizbang.Core.Perspectives.PartitionOwnershipLostException(mine.StreamId);
    }
    if (status == global::Whizbang.Core.Perspectives.PerspectiveWriteStatus.CursorMoved) {
      // #2788: a strict perspective's cursor moved on since the worker read it, so nothing was written; the worker reads
      // the cursor again and redoes the stream through the rewind. Never re-run per pair: that write would be stopped too.
      state!.DisposeSnapshots();
      throw new global::Whizbang.Core.Perspectives.PerspectiveCursorMovedException(mine.StreamId, mine.PerspectiveName);
    }
    if (status is global::Whizbang.Core.Perspectives.PerspectiveWriteStatus.Conflict
        or global::Whizbang.Core.Perspectives.PerspectiveWriteStatus.Failed) {
      state!.DisposeSnapshots();
      if (status == global::Whizbang.Core.Perspectives.PerspectiveWriteStatus.Failed) {
        _logger.LogWarning(
            outcome!.Value.Error,
            "[diag.write.failed] {PerspectiveName} stream {StreamId}: the database rejected the row in a set-based write; applying the batch per-pair",
            mine.PerspectiveName,
            mine.StreamId);
      } else {
        _logger.LogDebug(
            "Row for {PerspectiveName} stream {StreamId} changed after it was read for a set-based write; re-reading and re-applying per-pair",
            mine.PerspectiveName,
            mine.StreamId);
      }
      return await _runWithEventsLockedAsync(
          mine.StreamId, mine.PerspectiveName, mine.LastProcessedEventId, mine.Events,
          new ApplyPass(FirePreLifecycle: false, state.BackgroundTasks, BatchState: null), cancellationToken);
    }

    try {
      return await _finishApplyAsync(
          state!, rowChanged: status == global::Whizbang.Core.Perspectives.PerspectiveWriteStatus.Written, cancellationToken);
    } catch (Exception ex) when (ex is not global::Whizbang.Core.Perspectives.PerspectiveRowConflictException) {
      await _savePartialProgressAsync(state!, ex, cancellationToken);
      throw;
    }
  }

  /// <summary>
  /// A pair <see cref="PrepareAsync"/> prepared, with the state <see cref="CompleteAsync"/> needs: the fold, or the
  /// completion already decided (a batch the row already holds).
  /// </summary>
  private sealed class Prepared(
      PerspectiveRunnerBase<TPerspective, TModel> runner,
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      global::Whizbang.Core.Perspectives.PendingPerspectiveWrite? write,
      global::Whizbang.Core.Perspectives.PerspectivePerPairReason perPairReason,
      ApplyState? state,
      PerspectiveCursorCompletion? decided) : PreparedPerspectiveApply(streamId, perspectiveName, lastProcessedEventId, events, write, perPairReason) {
    public PerspectiveRunnerBase<TPerspective, TModel> Runner { get; } = runner;
    public ApplyState? State { get; } = state;
    public PerspectiveCursorCompletion? Decided { get; } = decided;
    public HeldRow? Held { get; init; }

    /// <inheritdoc/>
    public override global::Whizbang.Core.Perspectives.PerspectiveWriteBehindRow? WriteBehindRow => Held;

    /// <summary>The events folded, the collectives a replay merged among them; a pair decided without a fold holds its own.</summary>
    internal override int FoldedEventCount => State?.Events.Count ?? Events.Count;
  }

  /// <summary>
  /// The row a write-behind batch holds for a prepared pair (#2247): the folded model, serialized, on the database
  /// version its write was prepared on, with the metadata and scope that write records.
  /// </summary>
  private sealed class HeldRow(
      global::Whizbang.Core.Perspectives.PerspectiveApplyRead applyRead, Guid lastEventId, byte[] model)
      : global::Whizbang.Core.Perspectives.PerspectiveWriteBehindRow(applyRead, lastEventId, model.Length) {
    public override global::Whizbang.Core.Perspectives.PerspectiveStoredRow<T>? ReadAs<T>() where T : class =>
        new global::Whizbang.Core.Perspectives.PerspectiveStoredRow<TModel>(
            ApplyRead, global::System.Text.Json.JsonSerializer.Deserialize(model, _snapshotTypeInfo))
          as global::Whizbang.Core.Perspectives.PerspectiveStoredRow<T>;
  }

  /// <summary>
  /// Prepares an upsert, and for a write-behind batch (#2247) the row it holds: the folded model, serialized before the
  /// write strips a Split class model's promoted fields in place.
  /// </summary>
  private async Task<(global::Whizbang.Core.Perspectives.PendingPerspectiveWrite? Write, HeldRow? Held)> _prepareUpsertAsync(
      ApplyState state, CancellationToken cancellationToken) {
    var kept = state.BatchState?.KeepsModels(state.StreamId, state.PerspectiveName) == true
        ? global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state.UpdatedModel!, _snapshotTypeInfo)
        : null;
    var write = await _prepareRowWriteAsync(state, cancellationToken);
    return (write, write is not null && kept is not null ? _heldRowOf(state, kept) : null);
  }

  /// <summary>The row a write-behind batch holds once <paramref name="state"/>'s write is prepared (#2247).</summary>
  private static HeldRow _heldRowOf(ApplyState state, byte[] model) {
    var checkpoint = _checkpointOf(state);
    var metadata = checkpoint.ToMetadata();
    // The row's scope once the write lands: the scope written on an insert or a scope change, else the stored one.
    var scope = state.RowVersion.State == global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Absent
        || state.ScopeWrite.ForceUpdate
        ? state.ScopeWrite.Scope
        : state.ApplyRead.Scope;
    return new HeldRow(
        new global::Whizbang.Core.Perspectives.PerspectiveApplyRead(state.RowVersion, metadata, scope), checkpoint.EventId, model);
  }

  /// <summary>What a batch's row write does.</summary>
  private enum RowWriteKind {
    /// <summary>Nothing: no Apply produced a model, or a purged stream stayed purged.</summary>
    None,
    /// <summary>Remove the row an Apply purged.</summary>
    Purge,
    /// <summary>Write the folded model.</summary>
    Upsert,
    /// <summary>Write the records a delete, an undelete or a new life moved (#3063), each on its own life.</summary>
    Lives,
    /// <summary>
    /// Remove a stored row a rebuild's fold does not produce (#3081): no event produced a model, so the stream owes no row,
    /// and the row is stale. No purge marker: no event deleted the record, and a later event that produces a model writes
    /// the row again.
    /// </summary>
    RemoveStale,
  }

  /// <summary>
  /// One apply of one batch, from the row it read to the write it makes: what the per-pair attempt keeps in locals,
  /// kept here so a prepare can hand it to its completion (#2246). Fields, so the fold can alias them by reference.
  /// </summary>
  private sealed class ApplyState {
    public Guid StreamId;
    public string PerspectiveName = string.Empty;
    public Guid? LastProcessedEventId;
    public IReadOnlyList<MessageEnvelope<IEvent>> Events = [];
    public List<Task> BackgroundTasks = [];
    public TPerspective Perspective = null!;
    // The batch a prepare reads from (#2246), or null on the per-pair path.
    public global::Whizbang.Core.Perspectives.IPerspectiveBatchState? BatchState;

    // The read.
    public CollectiveFenceRead? CollectiveFence;
    public global::Whizbang.Core.Perspectives.PerspectiveApplyRead ApplyRead = global::Whizbang.Core.Perspectives.PerspectiveApplyRead.Unchecked;
    public global::Whizbang.Core.Perspectives.PerspectiveRowVersion RowVersion;
    public bool ModelLoadedFromDb;
    public bool StartedPurged;
    public bool Rebuilding;
    public global::Whizbang.Core.Lenses.PerspectiveMetadata? ExistingMetadata;
    // #3028: the current record's life, the id of the event that started it; null until the fold creates the record.
    public Guid? LifeId;
    // #3360: the events applied to the stream since its newest snapshot, before this batch.
    public int EventsSinceSnapshotBefore;
    // The row as stored, kept so a rebuild whose write is refused can tell an already-correct row from a stale one (#2252).
    public TModel? StoredModel;

    // The fold.
    public int EventsProcessed;
    public Guid? LastSuccessfulEventId;
    public string? LastSuccessfulEventType;
    public DateTime? LastSuccessfulEventAt;
    public List<MessageEnvelope<IEvent>> ProcessedEvents = [];
    public TModel? UpdatedModel;
    public bool HasWrittenUpdate;
    public bool CollectiveInFlight;
    // #2622: a live batch of a row a fan-out targets: the streams its keys took, and the foreign events it folded that
    // the sink had applied, for the lookup after the write.
    public FanOutKeys? LiveFanOutKeys;
    public HashSet<Guid>? FoldedFanOuts;
    public bool PendingPurge;
    public Guid? PurgeEventId;
    public string? PurgeEventType;
    public bool Resurrected;
    public int PurgedEventsSkipped;
    // #3063: the records a delete, an undelete or a new life moves, null while the batch moves none; the events skipped
    // on a deleted stream, the undeletes refused on a live one, and whether a purge in the batch removed every life.
    public global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel>? Lives;
    public int DeletedEventsSkipped;
    public int UndeleteConflicts;
    public bool PurgedInBatch;
    public PerspectiveScope? LastScope;
    public PerspectiveScope? ScopeEventScope;
    public JsonDocument? ModelAtLastEvent;

    // The write.
    // #2805: set once the batch's row write begins. From then on a failure is the write's: nothing in the batch is
    // applied, so no partial progress is saved over it.
    public bool RowWriteBegun;
    // #3447: the batch holds only events that can never change the stored row, so the row is not written and no snapshot follows.
    public bool LeavesTheRow;
    public RowWriteKind RowWrite;
    public long SaveStartTicks;
    public bool SnapshotDue;
    // #3360: the count the row write records: zero when a snapshot follows it, null when the perspective takes none.
    public int? RecordedEventsSinceSnapshot;
    public JsonDocument? SnapshotBeforeWrite;
    public long? CheckpointCommitSequence;
    // #2933: the row's recorded commit sequence when the batch holds an event the drain found after it in the stream's
    // order although stored below it; the checkpoint never records less, so the row still reads every event at or below
    // it as applied. Null for any other batch.
    public long? CommitSequenceFloor;
    public global::Whizbang.Core.Lenses.ScopeWrite ScopeWrite;
    // #2252: a rebuild's fold, taken before the write strips a Split class model's promoted fields; null for any other
    // apply. Taken for the per-pair write and a prepared one alike, since both strip the model the same way.
    public JsonDocument? FoldBeforeWrite;

    /// <summary>Releases the serialized models this apply took for a snapshot or a comparison it will no longer make.</summary>
    public void DisposeSnapshots() {
      SnapshotBeforeWrite?.Dispose();
      SnapshotBeforeWrite = null;
      ModelAtLastEvent?.Dispose();
      ModelAtLastEvent = null;
      FoldBeforeWrite?.Dispose();
      FoldBeforeWrite = null;
    }
  }

  /// <summary>
  /// What reading a batch decided: an apply to fold (<see cref="State"/>), a completion already reached (a rewind the
  /// read started, or a batch the row already holds), or, when preparing, a hand-back to the per-pair path.
  /// </summary>
  private sealed record BatchRead(
      ApplyState? State,
      PerspectiveCursorCompletion? Completion,
      global::Whizbang.Core.Perspectives.PerspectivePerPairReason PerPair) {
    public static implicit operator BatchRead(ApplyState state) =>
        new(state, null, global::Whizbang.Core.Perspectives.PerspectivePerPairReason.None);
    public static implicit operator BatchRead(PerspectiveCursorCompletion completion) =>
        new(null, completion, global::Whizbang.Core.Perspectives.PerspectivePerPairReason.None);
    public static implicit operator BatchRead(global::Whizbang.Core.Perspectives.PerspectivePerPairReason perPair) =>
        new(null, null, perPair);
  }

  /// <summary>The row as an apply reads it: its version, scope and metadata, and the model.</summary>
  private readonly record struct RowLoad(
      global::Whizbang.Core.Perspectives.PerspectiveApplyRead ApplyRead,
      TModel? Model,
      global::Whizbang.Core.Lenses.PerspectiveMetadata? Metadata);

  /// <summary>
  /// Reads the row a live apply folds onto: the one place it is read, and the seam a batched state source replaces
  /// with one read for every stream of a batch (#2246).
  /// </summary>
  /// <remarks>
  /// The row's version and metadata are read FIRST, then the model. The model can then never be older than the
  /// version the write is checked against: a writer that commits between the two reads moves the version and the
  /// write is refused, never landed. A store that tracks no versions returns Unchecked and the reads are exactly the
  /// ones the runner always made: the metadata is read on its own, and only for a row that exists outside a rebuild.
  /// </remarks>
  private async Task<RowLoad> _loadRowForApplyAsync(
      Guid streamId,
      string perspectiveName,
      bool rebuilding,
      global::Whizbang.Core.Perspectives.IPerspectiveBatchState? batchState,
      CancellationToken cancellationToken) {
    // A set-based batch's state source (#2246): no read for a stream it knows is new, and its one read per perspective
    // table for the rest. Whatever it cannot answer is read per stream, below.
    // A rebuild's batch (#2513) plans no stream as known new: the row it re-derives may exist.
    if (batchState is not null) {
      if (!rebuilding && batchState.IsKnownNew(streamId, perspectiveName)) {
        return new RowLoad(
            new global::Whizbang.Core.Perspectives.PerspectiveApplyRead(global::Whizbang.Core.Perspectives.PerspectiveRowVersion.Absent, null),
            null,
            null);
      }
      if (await batchState.ReadRowAsync(_perspectiveStore, streamId, perspectiveName, cancellationToken) is { } batched) {
        // A rebuild reads no recorded position, as the per-stream read below does not.
        return new RowLoad(batched.ApplyRead, batched.Model, batched.Model is null || rebuilding ? null : batched.ApplyRead.Metadata);
      }
    }
    var applyRead = await _perspectiveStore.ReadForApplyAsync(streamId, cancellationToken);
    var rowVersion = applyRead.Version;

    // Load current model or create new one. A checked read that found no row needs no model read.
    var currentModel = rowVersion.State == global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Absent
        ? null
        : await _perspectiveStore.GetByStreamIdAsync(
            streamId,
            cancellationToken
        );
    if (currentModel == null || rebuilding) {
      return new RowLoad(applyRead, currentModel, null);
    }
    var existingMetadata = rowVersion.IsChecked
        ? applyRead.Metadata
        : await _perspectiveStore.GetMetadataByStreamIdAsync(streamId, cancellationToken);
    return new RowLoad(applyRead, currentModel, existingMetadata);
  }

  /// <summary>
  /// How one per-pair apply runs, carried through its attempts as a value: whether the pre-perspective stages fire (false
  /// when a prepare already fired them), the detached stages the apply awaits before it returns, and the reads a
  /// rebuild's batch planned for it (#2513), null to read per stream. A retry after a conflict runs with neither: the
  /// stages announced the batch once, and the batch's reads are older than the row that moved.
  /// </summary>
  private readonly record struct ApplyPass(
      bool FirePreLifecycle,
      List<Task> BackgroundTasks,
      global::Whizbang.Core.Perspectives.IPerspectiveBatchState? BatchState);

  /// <summary>What a batch read reads: the pair, its events, and how the read is made.</summary>
  /// <param name="StreamId">The stream the batch belongs to.</param>
  /// <param name="PerspectiveName">The perspective the row belongs to.</param>
  /// <param name="LastProcessedEventId">The cursor the batch was read after.</param>
  /// <param name="Events">The batch's events, in apply order.</param>
  /// <param name="BackgroundTasks">The detached lifecycle stages the apply awaits before it returns.</param>
  /// <param name="Preparing">True when a prepare reads the batch, which hands a re-fold back to the per-pair path.</param>
  /// <param name="BatchState">The batch a prepare reads from (#2246), or null on the per-pair path.</param>
  private readonly record struct BatchRequest(
      Guid StreamId,
      string PerspectiveName,
      Guid? LastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> Events,
      List<Task> BackgroundTasks,
      bool Preparing,
      global::Whizbang.Core.Perspectives.IPerspectiveBatchState? BatchState);

  /// <summary>
  /// Reads the row and decides what the batch does before it is folded: re-fold the stream (an evicted row whose
  /// stream woke, or an event below the row's position), report a batch the row already holds, or fold. When
  /// the request is a prepare, the decisions that re-fold are handed back to the per-pair path instead of run.
  /// </summary>
  private async Task<BatchRead> _readBatchAsync(BatchRequest request, CancellationToken cancellationToken) {
    var streamId = request.StreamId;
    var perspectiveName = request.PerspectiveName;
    var events = request.Events;

    // #1963: when this apply may end in a snapshot of a row with collectives, the collective fence is read BEFORE the row,
    // and read again after the write; the snapshot records the first read's mark only when no collective of the row moved
    // across both reads, and is deferred otherwise. Before the row, only this runner's own count can say so (#3360): the
    // stream's is stored with the row.
    var collectiveFence = await _readCollectiveFenceWhenDueAsync(_eventsSinceSnapshot(streamId, null), events, cancellationToken);

    // A rebuild re-derives the row from its events (see below), so it reads no recorded position.
    var rebuilding = global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current
        is global::Whizbang.Core.Messaging.ProcessingMode.Rebuild;
    var loaded = await _loadRowForApplyAsync(streamId, perspectiveName, rebuilding, request.BatchState, cancellationToken);
    var applyRead = loaded.ApplyRead;
    var currentModel = loaded.Model;

    // Track whether the stream already exists in the DB. When it does not, the pre-created
    // empty default below is scaffolding for Apply input only - it must NOT be persisted
    // unless Apply actually returns a model. Otherwise ApplyResult.None() on a new stream
    // would insert a phantom default row.
    var modelLoadedFromDb = currentModel != null;
    // The row as stored, kept so a rebuild whose write is refused can tell an already-correct row from a stale one (#2252).
    var storedModel = rebuilding && modelLoadedFromDb ? currentModel : null;

    // Purge stays purged (issue #1027): true when the row is missing BECAUSE it was purged.
    var startedPurged = false;
    // #3063: the stream's most recent deleted record when it has no live one: the batch continues a deleted stream.
    global::Whizbang.Core.Perspectives.PerspectiveStoredLife<TModel>? startedDeleted = null;

    // Create new model if none exists (null from DB)
    if (currentModel == null) {
      (var missingDecided, startedPurged, startedDeleted) = await _readMissingOrDeletedRowAsync(request, rebuilding, cancellationToken);
      if (missingDecided is { } decided) {
        return decided;
      }
      if (startedDeleted is not null) {
        applyRead = startedDeleted.Read;
        loaded = new RowLoad(applyRead, null, startedDeleted.Read.Metadata);
      }
      currentModel = startedDeleted?.Model ?? CreateEmptyModel(streamId);
    }

    // #3360: only the row says that the events of earlier drains make this batch's snapshot due, so the fence is then read
    // here, after the row. That is as good as before it: the write lands only on the row version read above, so the row
    // written is the row as it stands at this read, and a collective that changes it from now on refuses the write.
    var eventsSinceSnapshot = _eventsSinceSnapshot(streamId, loaded.Metadata);
    collectiveFence ??= await _readCollectiveFenceWhenDueAsync(eventsSinceSnapshot, events, cancellationToken);

    // Idempotency guard: skip events already applied to this row.
    // The cursor advances in a separate transaction (PerspectiveCompletionFlushWorker) than
    // the row upsert (this method). When the worker dies between commits, the same events
    // get re-claimed and would re-apply to a populated model - duplicating list-style
    // projection rows.
    //
    // Idempotency filter. The decision lives in PerspectiveIdempotencyFilter so it is unit-tested
    // once rather than per generated runner; see its tests for each case. In short: compare
    // commit_sequence when both sides have one, compare event ids only when both are UUIDv7, and
    // otherwise defer - an event that cannot be shown to be applied is passed to Apply, because a
    // double-apply is visible and recoverable while a discarded event is neither.
    // A rebuild re-derives the row from its events, so the row's own recorded position is the one thing
    // it must not consult: every event IS already applied by that measure, the filter below drops the
    // whole batch, and the stream returns Completed having folded nothing while the rebuilder reports
    // success (#1313). Blue-green escaped this only because it writes into a fresh shadow table, where
    // no row loads and there is no position to compare against. The ambient mode is how the rebuilder
    // already tells generated runners what it is doing, which is what ProcessingModeAccessor is for.
    if (rebuilding) {
      // Re-derive, do not fold on top. A rebuild reads the stream whole, so starting from the stored row
      // applies every event a second time: an assignment survives that, an additive fold (Balance += Amount)
      // does not. Blue-green has always started empty, because it writes into a shadow table where no row
      // loads; this is the same thing for the modes that write the live table. modelLoadedFromDb is left
      // alone on purpose: it still describes the DATABASE, which is what decides insert versus update below.
      currentModel = CreateEmptyModel(streamId);
    }
    var existingMetadata = loaded.Metadata;
    if (!string.IsNullOrEmpty(existingMetadata?.EventId) && events.Count > 0) {
      (var filteredDecided, events) = await _filterAlreadyAppliedAsync(request, existingMetadata, cancellationToken);
      if (filteredDecided is { } decided) {
        return decided;
      }
    }

    // Get perspective instance from DI, and track progress from the row the batch folds onto.
    return new ApplyState {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      LastProcessedEventId = request.LastProcessedEventId,
      Events = events,
      BackgroundTasks = request.BackgroundTasks,
      BatchState = request.BatchState,
      Perspective = _serviceProvider.GetRequiredService<TPerspective>(),
      CollectiveFence = collectiveFence,
      ApplyRead = applyRead,
      RowVersion = applyRead.Version,
      ModelLoadedFromDb = modelLoadedFromDb,
      StartedPurged = startedPurged,
      Rebuilding = rebuilding,
      StoredModel = storedModel,
      ExistingMetadata = existingMetadata,
      EventsSinceSnapshotBefore = eventsSinceSnapshot,
      CommitSequenceFloor = events.Any(e => global::Whizbang.Core.Perspectives.FollowsCursorOrder.FollowsTheRow(
          e, perspectiveName, existingMetadata?.CommitSequence))
        ? existingMetadata!.CommitSequence
        : null,
      LastSuccessfulEventId = request.LastProcessedEventId,
      LastSuccessfulEventType = existingMetadata?.EventType,
      UpdatedModel = currentModel,
      // True once Apply has contributed a concrete model OR the row came from DB.
      // When false at save time, updatedModel is only the scaffolded default and must not be written.
      // #3081: a rebuild re-derives the row from empty, so a stored row is not a model it produced: only an Apply that
      // returns one is, and a fold with none removes the stored row (_noModelRowWrite) instead of writing the default.
      HasWrittenUpdate = modelLoadedFromDb && !rebuilding,
      PendingPurge = startedPurged,  // True while the stream is purged: the row is (to be) removed
      Lives = startedDeleted is { } deleted
        ? global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel>.Deleted(
            deleted.DeletedId, deleted.DeletedAt, deleted.Model, _lifeIdOf(existingMetadata, deleted.DeletedId))
        : null,
      LifeId = _lifeIdOf(existingMetadata, startedDeleted?.DeletedId, modelLoadedFromDb),
    };
  }

  /// <summary>
  /// What a batch does when its stream has no live record: continue its most recent deleted record (#3063), handed to
  /// the per-pair path when preparing, or else what a missing row decides (<see cref="_readMissingRowAsync"/>).
  /// </summary>
  /// <remarks>
  /// The most recent deleted record is read wherever it is kept, in the table or archived apart from the stream
  /// (<c>ReadLatestDeletedLifeAsync</c>), and an Undelete continues it: the store puts an archived one back from the
  /// archive rather than starting the record anew, because a rebuild replays the same Undelete onto the same record, so
  /// the live result and the rebuild's agree.
  /// </remarks>
  private async ValueTask<(BatchRead? Decided, bool StartedPurged, global::Whizbang.Core.Perspectives.PerspectiveStoredLife<TModel>? Deleted)> _readMissingOrDeletedRowAsync(
      BatchRequest request, bool rebuilding, CancellationToken cancellationToken) {
    var known = rebuilding ? false : await _knowsDeletedLifeAsync(request, cancellationToken);
    if (known == true && request.Preparing) {
      // The batch found a deleted record: only the stream's own run continues one, so it is not read here.
      return (global::Whizbang.Core.Perspectives.PerspectivePerPairReason.DeletedStream, false, null);
    }
    var deleted = known == false ? null : await _perspectiveStore.ReadLatestDeletedLifeAsync(request.StreamId, cancellationToken);
    if (deleted is not null) {
      return request.Preparing
        ? (global::Whizbang.Core.Perspectives.PerspectivePerPairReason.DeletedStream, false, null)
        : (null, false, deleted);
    }
    var (decided, startedPurged) = await _readMissingRowAsync(request, cancellationToken);
    return (decided, startedPurged, null);
  }

  /// <summary>
  /// Whether a stream with no live record holds a deleted record (#3063): false when it cannot (a perspective that never
  /// deletes, no events, a stream the batch knows is new) or the batch found none, true when the batch found one, and null
  /// when only the stream's own read can tell. A perspective that never deletes and a new stream pay nothing.
  /// </summary>
  /// <remarks>
  /// A set-based batch answers for every missing row of the perspective with one query
  /// (<see cref="global::Whizbang.Core.Perspectives.IPerspectiveBatchState.HasDeletedLifeAsync{TModel}"/>), so no stream of
  /// the batch is asked on its own.
  /// </remarks>
  private async ValueTask<bool?> _knowsDeletedLifeAsync(BatchRequest request, CancellationToken cancellationToken) {
    var (streamId, perspectiveName, batchState) = (request.StreamId, request.PerspectiveName, request.BatchState);
    if (!_traits.KeepsLives || request.Events.Count == 0 || batchState?.IsKnownNew(streamId, perspectiveName) == true) {
      return false;
    }
    return batchState is null
      ? null
      : await batchState.HasDeletedLifeAsync(_perspectiveStore, streamId, perspectiveName, cancellationToken);
  }

  /// <summary>
  /// The row of an evicted stream that woke (#1483, #1739): re-folded through the rewind core from a floor it can read,
  /// or, for an ephemeral perspective with no readable floor, null after a warning, and the batch starts it fresh.
  /// </summary>
  /// <remarks>
  /// The rebuild is the rewind CORE (latest snapshot + the events after it; the incoming events are
  /// already stored, so the replay includes them). The eviction kept exactly that snapshot. The core
  /// variant is required because RunAsync already holds the apply lock the public RewindAndRunAsync
  /// acquires. An ephemeral perspective's history before its snapshot is reaped, so it rebuilds only
  /// from a snapshot floor it can READ; with none, nothing can rebuild the row and it starts fresh from
  /// this batch, with a warning, because the earlier state is gone. A floor written in an older snapshot
  /// format is the same case (issue #1506): the rewind could not restore it, would find no floor, and
  /// would drop this batch as a late straggler, leaving the row missing until the next event.
  /// </remarks>
  private async Task<BatchRead?> _resurrectEvictedRowAsync(BatchRequest request, CancellationToken cancellationToken) {
    var streamId = request.StreamId;
    var perspectiveName = request.PerspectiveName;
    var firstEventId = request.Events[0].MessageId.Value;
    var (floorState, floorSnapshotEventId) = !_traits.IsEphemeral
        ? (EvictedRowFloor.Readable, Guid.Empty)
        : await _evictedRowFloorAsync(streamId, perspectiveName, firstEventId, cancellationToken);
    if (floorState == EvictedRowFloor.Readable) {
      _logger.LogInformation(
          "Row for stream {StreamId} in {PerspectiveName} is missing but the stream has history: resurrecting via re-fold",
          streamId,
          perspectiveName
      );
      return await _rewindAndRunCoreAsync(
          streamId, perspectiveName, firstEventId, null, cancellationToken);
    }
    if (floorState == EvictedRowFloor.Stale) {
      _logger.LogWarning(
          "Row for stream {StreamId} in {PerspectiveName} was evicted and its ephemeral history is reaped; its snapshot at {SnapshotEventId} has a stale serialization version and cannot be restored, so starting it fresh from event {EventId}",
          streamId,
          perspectiveName,
          floorSnapshotEventId,
          firstEventId
      );
    } else {
      _logger.LogWarning(
          "Row for stream {StreamId} in {PerspectiveName} was evicted and its ephemeral history is reaped with no snapshot to restore from; starting it fresh from event {EventId}",
          streamId,
          perspectiveName,
          firstEventId
      );
    }
    return null;
  }

  /// <summary>
  /// What a batch does when its row is missing: re-fold an evicted row whose stream woke, hand a prepare back to the
  /// per-pair path, or fold onto a new model, purged when the stream carries a purge marker.
  /// </summary>
  private async ValueTask<(BatchRead? Decided, bool StartedPurged)> _readMissingRowAsync(
      BatchRequest request, CancellationToken cancellationToken) {
    var streamId = request.StreamId;
    var perspectiveName = request.PerspectiveName;
    var events = request.Events;
    // Resurrection-on-wake (perspective row retention, issue #1483): for a perspective whose rows
    // can be evicted (a row TTL, a row cap, or a stream-group membership the cascade evicts through)
    // a missing row is ambiguous: a brand-new stream OR an evicted row whose stream just woke. The row
    // is the fold of ALL its events, so applying only this batch onto a fresh model would silently
    // build a partial row nothing ever repairs. Probe the log for pre-batch history OF THE EVENT TYPES
    // THIS PERSPECTIVE FOLDS: that means evicted-and-woken. The probe is perspective-aware on purpose
    // (issue #696): a stream shared by several contracts holds history this perspective never folded,
    // and "any earlier event" read that as an evicted row on every first contact. A perspective whose
    // rows nothing can evict never probes, so it pays nothing. A row an archive dropped or moved out of its table
    // (#1739, [ArchivedStreamRows] Drop or Archive) is missing the same way when its stream comes back, and is rebuilt
    // the same way (_resurrectEvictedRowAsync).
    if (events.Count > 0
        && (global::Whizbang.Core.Perspectives.PerspectiveRowEviction.CanEvict(typeof(TModel))
            || global::Whizbang.Core.Archival.ArchivedStreamRowPolicies.RemovesRows(_traits.ArchivedStreamRowsName))
        && await _hasHistoryBeforeAsync(streamId, perspectiveName, events[0].MessageId.Value, request.BatchState, cancellationToken)) {
      if (request.Preparing) {
        return ((BatchRead)global::Whizbang.Core.Perspectives.PerspectivePerPairReason.MissingRowWithHistory, false);
      }
      if (await _resurrectEvictedRowAsync(request, cancellationToken) is { } resurrected) {
        return (resurrected, false);
      }
    }

    // Purge stays purged (issue #1027). A missing row is otherwise a new stream; when the stream carries a
    // purge marker it is a purged one, and this batch is skipped unless an Apply resurrects it. Consulted
    // only here, on a missing row, and a marker exists only after a purge, so a stream that was never purged
    // (new or live) is never affected and the steady state pays nothing.
    // <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
    var startedPurged = events.Count > 0 && await _isPurgedForApplyAsync(streamId, perspectiveName, request.BatchState, cancellationToken);
    if (startedPurged && request.Preparing) {
      return ((BatchRead)global::Whizbang.Core.Perspectives.PerspectivePerPairReason.PurgedStream, true);
    }

    _logger.LogDebug(
        "No existing model found for stream {StreamId} in {PerspectiveName}, creating new model",
        streamId,
        perspectiveName
    );
    return (null, startedPurged);
  }

  /// <summary>
  /// The re-fold of a batch holding an event below the row's recorded position (#1347), or null when it holds none.
  /// </summary>
  /// <remarks>
  /// An event below the row's recorded position is not dropped on that evidence alone (#1347): the row can have been
  /// moved past it by a later batch without ever folding it, and the worker's cursor check cannot see that when the
  /// stream has no cursor or a cursor behind the row. Re-fold the stream from the earliest such event instead; this
  /// runs under the apply lock already held, which is why it calls the core and not RewindAndRunAsync. A prepare
  /// hands the pair to the per-pair path, which re-folds it the same way.
  /// </remarks>
  private async Task<BatchRead?> _rewindBelowPositionAsync(
      BatchRequest request, global::Whizbang.Core.Lenses.PerspectiveMetadata existingMetadata, CancellationToken cancellationToken) {
    var streamId = request.StreamId;
    var perspectiveName = request.PerspectiveName;
    var events = request.Events;
    var lastAppliedEventId = existingMetadata.EventId;
    var lastAppliedCommitSequence = existingMetadata.CommitSequence;
    // #2933: an event the drain found after the row in the stream's order, although stored below it, is applied in order;
    // it is no anchor.
    var rewindAnchor = global::Whizbang.Core.Perspectives.PerspectiveIdempotencyFilter.FindRewindAnchor(
        lastAppliedEventId, lastAppliedCommitSequence,
        events
          .Where(e => !global::Whizbang.Core.Perspectives.FollowsCursorOrder.FollowsTheRow(e, perspectiveName, lastAppliedCommitSequence))
          .Select(e => (e.MessageId.Value, e.LocalCommitSequence)));
    if (rewindAnchor is not Guid anchorEventId) {
      return null;
    }
    if (request.Preparing) {
      return global::Whizbang.Core.Perspectives.PerspectivePerPairReason.RewindBelowPosition;
    }
    var anchorCommitSequence = events.First(e => e.MessageId.Value == anchorEventId).LocalCommitSequence;
    _logger.LogWarning(
        "[diag.filter.rewind-below-position] {PerspectiveName} stream {StreamId}: event {AnchorEventId} at commit sequence {AnchorCs} is below the row's recorded position {LastCs} ({LastEventId}); rewinding instead of filtering {Count} event(s) as already applied",
        perspectiveName,
        streamId,
        anchorEventId,
        anchorCommitSequence,
        lastAppliedCommitSequence,
        lastAppliedEventId,
        events.Count);
    return await _rewindAndRunCoreAsync(streamId, perspectiveName, anchorEventId, anchorCommitSequence, cancellationToken);
  }

  /// <summary>
  /// The idempotency filter of a batch onto a row with a recorded position: a re-fold for an event below it, the
  /// completion of a batch the row already holds whole, or the events the row does not hold yet.
  /// </summary>
  private async ValueTask<(BatchRead? Decided, IReadOnlyList<MessageEnvelope<IEvent>> Events)> _filterAlreadyAppliedAsync(
      BatchRequest request, global::Whizbang.Core.Lenses.PerspectiveMetadata existingMetadata, CancellationToken cancellationToken) {
    var events = request.Events;
    if (await _rewindBelowPositionAsync(request, existingMetadata, cancellationToken) is { } rewound) {
      return (rewound, events);
    }
    var lastAppliedEventId = existingMetadata.EventId;
    var lastAppliedCommitSequence = existingMetadata.CommitSequence;
    var filtered = new List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>(events.Count);
    foreach (var e in events) {
      // #2933: an event the drain found after the row in the stream's order is not applied yet, whatever its commit sequence.
      var isAlreadyApplied = !global::Whizbang.Core.Perspectives.FollowsCursorOrder.FollowsTheRow(
          e, request.PerspectiveName, lastAppliedCommitSequence)
        && global::Whizbang.Core.Perspectives.PerspectiveIdempotencyFilter.IsAlreadyApplied(
          lastAppliedEventId, lastAppliedCommitSequence, e.MessageId.Value, e.LocalCommitSequence);
      if (!isAlreadyApplied) {
        filtered.Add(e);
      }
    }
    if (filtered.Count == events.Count) {
      return (null, filtered);
    }
    if (filtered.Count == 0) {
      // All events already applied. Status MUST be Completed (not None) so the
      // PerspectiveWorker enqueues each EventWorkId for deletion from wh_perspective_events
      // - otherwise claim_orphaned_perspective_events keeps re-claiming the same rows
      // every safety-net interval and we get a hot loop of "Skipped already-applied".
      // The events ARE done from the perspective-events table standpoint; the runner just
      // had no model work to do because the row already reflects them.
      _logAllDropped(request, existingMetadata);
      var alreadyAppliedAsGuid = Guid.TryParse(lastAppliedEventId, out var parsed) ? parsed : Guid.Empty;
      return (new PerspectiveCursorCompletion {
        StreamId = request.StreamId,
        PerspectiveName = request.PerspectiveName,
        PerspectiveType = typeof(TPerspective),
        LastEventId = alreadyAppliedAsGuid != Guid.Empty ? alreadyAppliedAsGuid : (request.LastProcessedEventId ?? Guid.Empty),
        Status = PerspectiveProcessingStatus.Completed,
        EventsProcessed = 0,
        RowChanged = false,  // every event was judged already applied, so the model was not touched
        ProcessedEventIds = [.. events.Select(e => e.MessageId.Value)]
      }, filtered);
    }
    _logPartialDropped(request, existingMetadata, filtered);
    return (null, filtered);
  }

  /// <summary>
  /// Partial skip: SOME events filtered, SOME pass through to Apply. Surface the dropped ids + cs so we can correlate
  /// against wh_event_store and confirm whether they were already in ProcessedLineNumbers / equivalent idempotency state.
  /// </summary>
  private void _logPartialDropped(
      BatchRequest request,
      global::Whizbang.Core.Lenses.PerspectiveMetadata existingMetadata,
      List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> filtered) {
    if (!_logger.IsEnabled(LogLevel.Debug)) {
      return;
    }
    var events = request.Events;
    var droppedIds = string.Join(",", events.Where(e => !filtered.Contains(e)).Select(e => e.MessageId.Value.ToString("D")));
    var droppedSeqs = string.Join(",", events.Where(e => !filtered.Contains(e)).Select(e => Convert.ToString(e.LocalCommitSequence, global::System.Globalization.CultureInfo.InvariantCulture)));
    _logger.LogDebug(
        "[diag.filter.partial-dropped] {Skipped} events filtered as 'already applied' for {PerspectiveName} stream {StreamId}: persistedEventId={LastEventId} persistedCs={LastCs} droppedEventIds=[{DroppedIds}] droppedCs=[{DroppedSeqs}] remaining={Remaining}",
        events.Count - filtered.Count,
        request.PerspectiveName,
        request.StreamId,
        existingMetadata.EventId,
        existingMetadata.CommitSequence,
        droppedIds,
        droppedSeqs,
        filtered.Count);
  }

  /// <summary>
  /// Warning, not Debug. Every event in the batch was judged already-applied, so the batch is about to report Completed
  /// and have the work rows deleted without touching the model. When that judgement is right the line is redundant with
  /// the cursor; when it is wrong it is the only trace that a write was dropped, and at Debug nobody sees it. A whole
  /// batch filtered is rare enough in a healthy system to afford the level; the partial case stays at Debug.
  /// </summary>
  private void _logAllDropped(BatchRequest request, global::Whizbang.Core.Lenses.PerspectiveMetadata existingMetadata) {
    if (!_logger.IsEnabled(LogLevel.Warning)) {
      return;
    }
    var events = request.Events;
    var droppedIds = string.Join(",", events.Select(e => e.MessageId.Value.ToString("D")));
    // Only a stamped event is judged applied (PerspectiveIdempotencyFilter), so every dropped one has a commit sequence.
    var droppedSeqs = string.Join(",", events.Select(e => Convert.ToString(e.LocalCommitSequence, global::System.Globalization.CultureInfo.InvariantCulture)));
    _logger.LogWarning(
        "[diag.filter.all-dropped] {Skipped} events filtered as 'already applied' for {PerspectiveName} stream {StreamId}: persistedEventId={LastEventId} persistedCs={LastCs} droppedEventIds=[{DroppedIds}] droppedCs=[{DroppedSeqs}] returning Completed (events will be deleted from wh_perspective_events)",
        events.Count,
        request.PerspectiveName,
        request.StreamId,
        existingMetadata.EventId,
        existingMetadata.CommitSequence,
        droppedIds,
        droppedSeqs);
  }

  /// <summary>
  /// Folds the batch onto the row it read: the pre-perspective stages, the collectives a replay interleaves, and every
  /// event's Apply, in order and in memory. The fold of the per-pair path and of a prepare.
  /// </summary>
  private async Task _foldAsync(ApplyState state, bool firePreLifecycle, CancellationToken cancellationToken) {
    var events = state.Events;

    // Invoke PrePerspective lifecycle receptors (once for each event of the batch, and not again
    // when a refused write re-runs the batch)
    if (firePreLifecycle && events.Count > 0) {
      await _firePrePerspectiveStagesAsync(state, cancellationToken);
    }

    // Check if per-event tracing is enabled
    var enableEventSpans = _tracingOptions?.CurrentValue.EnablePerspectiveEventSpans ?? false;
    var appliedEventTypes = new global::System.Collections.Generic.List<string>();

    // Replay/rebuild only: interleave this tenant's collective events for the model into the stream's replay,
    // ordered by message id among the per-stream events - so a set-based collective mutation is reproduced
    // per-row and survives the rebuild. No-op during live drain, or when the model has no [CollectiveApplyFor]
    // handler / no applier is registered (the call returns the same list unchanged).
    if (_collectiveReplayApplier is not null && events.Count > 0) {
      events = await _collectiveReplayApplier.InterleaveForReplayAsync(
          typeof(TModel), events, state.StreamId, cancellationToken);
      state.Events = events;
    }

    // #2621: a rebuild of a row a fan-out targets folds the foreign events of the streams its keys take, in commit order
    // with its own. A rebuild folds the row from its first event, so each key an event sets brings the fan-outs of its
    // stream committed after that event in.
    // #2622: a live batch does the same, so the row comes out as its replay: the sink may already have applied a fan-out
    // committed after one of the batch's events, to the row before that event (a key the row held), or to no row (a key
    // the event gives it). Each such fan-out the sink has applied folds again after the event; one it has not, it applies
    // after this write, which is its place in commit order too.
    var fanOutKeys = _modelHasFanOuts() ? new FanOutKeys() : null;
    var replaying = _replaying();
    if (fanOutKeys is not null && !replaying && events.Count > 0) {
      state.LiveFanOutKeys = fanOutKeys;
      var withHeldKeys = new global::System.Collections.Generic.List<MessageEnvelope<IEvent>>(events);
      await _mergeTakenFanOutsAsync(withHeldKeys, 0, state.UpdatedModel, fanOutKeys, _takenAt(events[0]), admit: null, cancellationToken);
      events = withHeldKeys;
    }
    var folded = await _foldEventsAsync(
        state, events, fanOutKeys, enableEventSpans, appliedEventTypes, throughLastOwnEvent: false, cancellationToken);
    if (fanOutKeys is not null && replaying) {
      state.Events = folded;
    }

    // Add summary tags to parent activity (Perspective RunAsync span from PerspectiveWorker)
    // These tags show which events were processed even when per-event spans are disabled
    _tagAppliedEvents(state.EventsProcessed, appliedEventTypes);
  }

  /// <summary>
  /// The pre-perspective stages of a batch, for each of its events whose type has a receptor at the stage: the detached
  /// one started on its own thread and handed to the batch's background tasks, and the inline one awaited, event by
  /// event in the batch's order.
  /// </summary>
  /// <remarks>
  /// Each perspective stage fires once per event per perspective (fundamentals/receptors/exactly-once-firing), as the
  /// per-pair path's coordinator fires it. Firing for the batch's first event alone skipped every later event's
  /// receptors, which showed once the batch took its stream's order (#2551) and a stream's first event was no longer
  /// the one a receptor waited on. The invoker's stage tracker keys each firing by message, stage and perspective, so an
  /// event the worker already announced is not announced again.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowConflictRetryTests.cs:PreLifecycleReceptors_FireForEveryEventOfTheBatch_OncePerEventAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowConflictRetryTests.cs:PreLifecycleReceptors_OnlyTheSecondEventsTypeHasOne_FireForThatEventAloneAsync</tests>
  private async Task _firePrePerspectiveStagesAsync(ApplyState state, CancellationToken cancellationToken) {
    // Slice 30A gates short-circuit when no receptor is registered. Original code consulted
    // only the source-generated compile-time WhizbangReceptorRegistryQuery, which has the
    // same blind spot as the InboxDispatchWorker / TransportConsumerWorker fixes: services
    // whose generated contribution lists no compile-time receptor for a stage would silently
    // skip the spawn even when an integration-test wait helper (or any production runtime
    // registration) was listening at that stage. Resolve the runtime IReceptorRegistry once
    // here and OR the compile-time check with a per-Type lookup; GetReceptorsFor returns
    // compile-time entries concatenated with runtime ones, so the per-Type call subsumes the
    // static check in the common case. The static fallback covers harnesses that don't
    // register IReceptorRegistry in DI.
    var runtimeReceptorRegistry = _serviceProvider.GetService<global::Whizbang.Core.Messaging.IReceptorRegistry>();

    var context = new LifecycleExecutionContext {
      CurrentStage = LifecycleStage.PrePerspectiveDetached,
      StreamId = state.StreamId,
      PerspectiveType = typeof(TPerspective),
      EventId = null,  // No specific event ID yet (haven't processed)
      LastProcessedEventId = state.LastProcessedEventId,
      ProcessingMode = global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current
    };

    // Slice 30A - gate the dedicated-OS-thread spawn on the receptor registries. When no event
    // of the batch has a PrePerspectiveDetached receptor the spawn is pure overhead:
    // BackgroundStageDispatch.StartLongRunning creates an OS thread via
    // TaskCreationOptions.LongRunning (~5-10 ms on Linux), and the drain awaits this task via
    // backgroundTasks below. One thread announces every event that has one, so a batch never
    // spawns a thread per event. Tag dispatch fires from the inline path below so skipping the
    // spawn does not lose tag side-effects.
    var detached = _eventsWithPreReceptors(state.Events, LifecycleStage.PrePerspectiveDetached, runtimeReceptorRegistry);
    if (detached.Count > 0) {
      // Fire ASYNC hooks (non-blocking - runs concurrently with perspective processing).
      // Use BackgroundStageDispatch.StartLongRunning (dedicated thread) instead of Task.Run
      // (pooled thread) so this stage isn't starved when the ThreadPool is saturated by EF
      // continuations + transport callbacks during heavy processing. This invocation IS awaited
      // via backgroundTasks below - without LongRunning, pool starvation causes the await to
      // block past the test deadline even though the body is trivial.
      _startDetachedStage(state, detached, context with { CurrentStage = LifecycleStage.PrePerspectiveDetached });
    }

    // Slice 30A - same gate for inline PrePerspective. Inline cost is lower (no OS thread
    // spawn) but still includes a DI scope creation + IReceptorInvoker lookup + security
    // context establishment. Skip when no event of the batch has an inline receptor.
    var inline = _eventsWithPreReceptors(state.Events, LifecycleStage.PrePerspectiveInline, runtimeReceptorRegistry);
    if (inline.Count > 0) {
      // Fire INLINE hooks (blocking, transactional)
      await using var lifecycleScope = _scopeFactory.CreateAsyncScope();
      var receptorInvoker = lifecycleScope.ServiceProvider.GetService<global::Whizbang.Core.Messaging.IReceptorInvoker>();
      if (receptorInvoker is not null) {
        foreach (var envelope in inline) {
          await receptorInvoker.InvokeAsync(envelope, LifecycleStage.PrePerspectiveInline, context with { CurrentStage = LifecycleStage.PrePerspectiveInline }, cancellationToken);
        }
      }
    }
  }

  /// <summary>
  /// Starts a detached stage of an apply on its own thread, for each of <paramref name="envelopes"/> in turn, and hands it
  /// to the apply, which waits for it at its end, and to the host, whose stop waits for it (#3336).
  /// </summary>
  /// <remarks>
  /// The apply is not enough to wait for it: one that fails, is canceled, or was prepared for a batch that never completes
  /// it ends before that wait, and the stage ran on into a stopping host's disposed service provider. The stage runs on the
  /// host's detached-stage token, as every detached stage does (#2661): the apply's own is a lease that ends with the
  /// apply, and a stage it cut short would not run again in this process, whose stage tracker holds its claim.
  /// </remarks>
  /// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-at-host-stop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Shutdown/EndedApplyDetachedStageHostStopTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/RunnerBase/RunnerBaseDetachedStageTests.cs</tests>
  private void _startDetachedStage(
      ApplyState state, IReadOnlyList<MessageEnvelope<IEvent>> envelopes, LifecycleExecutionContext context) {
    var hostStopping = global::Whizbang.Core.Lifecycle.DetachedStageCancellation.HostStopping(_serviceProvider);
    var stage = global::Whizbang.Core.Workers.BackgroundStageDispatch.StartLongRunning(async () => {
      await using var lifecycleScope = _scopeFactory.CreateAsyncScope();
      var receptorInvoker = lifecycleScope.ServiceProvider.GetService<global::Whizbang.Core.Messaging.IReceptorInvoker>();
      if (receptorInvoker is not null) {
        foreach (var envelope in envelopes) {
          await receptorInvoker.InvokeAsync(envelope, context.CurrentStage, context, hostStopping);
        }
      }
    }, CancellationToken.None);
    state.BackgroundTasks.Add(stage);
    var observed = _observeDetachedStageAsync(stage, context.CurrentStage, state.PerspectiveName, state.StreamId, hostStopping);
    _serviceProvider.GetService<DetachedLifecycleWork>()?.Track(observed);
  }

  /// <summary>
  /// Logs how a detached stage ended when it did not finish. Its apply may have ended first, and then nothing else says
  /// so. Never throws: the stage's own task carries the failure to an apply still waiting for it.
  /// </summary>
  private async Task _observeDetachedStageAsync(
      Task stage, LifecycleStage name, string perspectiveName, Guid streamId, CancellationToken hostStopping) {
    try {
      await stage.ConfigureAwait(false);
    } catch (OperationCanceledException ex) when (hostStopping.IsCancellationRequested) {
      _logger.LogInformation(
          ex,
          "Detached lifecycle stage {Stage} of {PerspectiveName} stream {StreamId} did not finish: the host is stopping",
          name,
          perspectiveName,
          streamId);
    } catch (OperationCanceledException ex) {
      _logger.LogWarning(
          ex,
          "Detached lifecycle stage {Stage} of {PerspectiveName} stream {StreamId} was canceled by its receptor before it finished",
          name,
          perspectiveName,
          streamId);
    } catch (Exception ex) {
      _logger.LogError(
          ex,
          "Detached lifecycle stage {Stage} of {PerspectiveName} stream {StreamId} failed",
          name,
          perspectiveName,
          streamId);
    }
  }

  /// <summary>
  /// Waits for the detached stages an apply started, and throws the failure of one that failed. The apply's token ends the
  /// wait, not the stages: one that never ends cannot hold its stream past the lease, and the host's stop waits for it.
  /// </summary>
  private static Task _detachedStagesEndedAsync(ApplyState state, CancellationToken cancellationToken) =>
    Task.WhenAll(state.BackgroundTasks).WaitAsync(cancellationToken);

  /// <summary>
  /// The events of a batch whose type has a receptor at <paramref name="stage"/>, in the batch's order: by the runtime
  /// registry, which includes the compile-time entries, or by the source-generated registry when no runtime one is
  /// registered or it lists none.
  /// </summary>
  private static List<MessageEnvelope<IEvent>> _eventsWithPreReceptors(
      IReadOnlyList<MessageEnvelope<IEvent>> events, LifecycleStage stage,
      global::Whizbang.Core.Messaging.IReceptorRegistry? runtimeReceptorRegistry) =>
    [.. events.Where(envelope => {
      var type = envelope.Payload.GetType();
      return runtimeReceptorRegistry?.GetReceptorsFor(type, stage).Count > 0
        || global::Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.HasReceptors(stage, PerspectiveRunnerTypeNames.ReceptorKey(type));
    })];

  /// <summary>
  /// Tags the current activity with how many events the batch applied and of which types, grouped with counts (e.g.
  /// "OrderCreated:3, OrderUpdated:2"), so the span says what was processed even when per-event spans are disabled.
  /// </summary>
  private static void _tagAppliedEvents(int eventsProcessed, List<string> appliedEventTypes) {
    if (eventsProcessed <= 0 || Activity.Current is not { } currentActivity) {
      return;
    }
    currentActivity.SetTag("whizbang.perspective.events_applied", eventsProcessed);
    var eventTypeCounts = appliedEventTypes
      .GroupBy(t => t)
      .Select(g => $"{g.Key}:{g.Count()}")
      .ToArray();
    currentActivity.SetTag("whizbang.perspective.event_types", string.Join(", ", eventTypeCounts));
  }

  /// <summary>
  /// Applies each event of the batch to the model, in memory: the one live fold, of the per-pair path, a prepare, a
  /// rebuild and the reap-boundary bootstrap. Each step lands in the apply's state as it is taken, so a failure part-way
  /// saves exactly the progress made. Each event is folded by instance helpers over that one state object, so the loop
  /// allocates nothing of its own per event. With <paramref name="fanOutKeys"/>, each of the row's own events that gives
  /// a fan-out key a stream brings that stream's fan-outs committed after it into what is left to fold (#2621); with
  /// <paramref name="throughLastOwnEvent"/> the fold ends at the row's last own event. Returns the events it folded.
  /// </summary>
  private async Task<IReadOnlyList<MessageEnvelope<IEvent>>> _foldEventsAsync(
      ApplyState state,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      FanOutKeys? fanOutKeys,
      bool enableEventSpans,
      List<string> appliedEventTypes,
      bool throughLastOwnEvent,
      CancellationToken cancellationToken) {
    var skipped = _skipToUnconditionalPurge(state, events);
    // #2621: a fold that merges fan-outs adds to what is left, so it folds a copy it can grow; any other folds as given.
    var growing = fanOutKeys is null ? null : new global::System.Collections.Generic.List<MessageEnvelope<IEvent>>(skipped);
    IReadOnlyList<MessageEnvelope<IEvent>> foldEvents = growing ?? skipped;
    // Merging adds only other streams' events, so the row's own events left to fold are counted once.
    var ownLeft = throughLastOwnEvent ? foldEvents.Count(static e => e.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent) : -1;

    // Process all events in order, reading the list as it goes.
    for (var i = 0; i < foldEvents.Count; i++) {
      if (ownLeft == 0) {
        growing!.RemoveRange(i, growing.Count - i);
        break;
      }

      // Phase H step 9 slice 4: cooperative cancellation between events. Apply itself is a
      // pure synchronous function and can't be canceled mid-call, but we check the lease
      // token between events so a hot stream with N pending events doesn't run past the
      // deadline. The dispatch worker's LeaseHandle (constructed at drain start) is what
      // drives this token; without the check the apply loop would ignore the deadline and
      // a runaway perspective could park the drain pump for many minutes.
      cancellationToken.ThrowIfCancellationRequested();

      var envelope = foldEvents[i];
      // #2918: the model this event folds onto, which a collective's snapshot may serialize, has its keys cached.
      await _keysOfAsync(state.UpdatedModel, cancellationToken);
      _foldEvent(state, envelope, enableEventSpans, appliedEventTypes);
      if (envelope.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent) {
        ownLeft--;
        if (fanOutKeys is not null) {
          await _mergeTakenFanOutsAsync(growing!, i + 1, state.UpdatedModel, fanOutKeys, _takenAt(envelope), admit: null, cancellationToken);
        }
      }
    }
    // #2918: the folded model's keys are cached before the row write, its snapshot or its held row serializes it.
    await _keysOfAsync(state.UpdatedModel, cancellationToken);
    return foldEvents;
  }

  /// <summary>Whether this fold is a rebuild or a replay, as opposed to the live drain.</summary>
  private static bool _replaying() =>
    global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current is global::Whizbang.Core.Messaging.ProcessingMode.Rebuild or global::Whizbang.Core.Messaging.ProcessingMode.Replay;

  /// <summary>Whether a perspective declares a fan-out to this runner's model (#2621), asked of the replay applier.</summary>
  private bool _modelHasFanOuts() => _collectiveReplayApplier?.FoldsFanOutsInto(typeof(TModel)) == true;

  /// <summary>The foreign streams the row's fan-out keys hold; none for no row.</summary>
  private global::System.Collections.Generic.IReadOnlyList<Guid> _fanOutKeysOf(TModel? model) =>
    model is null ? [] : _collectiveReplayApplier!.FanOutKeysOf(typeof(TModel), model);

  /// <summary>
  /// The foreign streams a replay's row has taken through its fan-out keys (#2621), each with where it took it: the event
  /// that set the key, or the replay's start for a key the row it started from held. A key's stream brings its fan-outs
  /// into the fold once, those committed after where the row took it, which are the ones the live update reached the row
  /// with; a key the row takes again later folds the same fan-outs, each only while the key holds its stream.
  /// </summary>
  private sealed class FanOutKeys {
    private readonly global::System.Collections.Generic.Dictionary<Guid, global::Whizbang.Core.Perspectives.CollectiveReplayStart> _taken = [];

    /// <summary>Records <paramref name="key"/> as taken at <paramref name="start"/>; false when it was taken before.</summary>
    public bool Take(Guid key, global::Whizbang.Core.Perspectives.CollectiveReplayStart start) => _taken.TryAdd(key, start);

    /// <summary>Where <paramref name="key"/>, which the replay took, was taken.</summary>
    public global::Whizbang.Core.Perspectives.CollectiveReplayStart StartOf(Guid key) => _taken[key];
  }

  /// <summary>
  /// After a live write of a row a fan-out targets (#2622), asks whether the sink applied a foreign event of one of the
  /// row's keys that the write missed: its update ran while the row had no key, and the row's read ran before the event
  /// committed. Such a row is rewound from the batch's first event. A replay, a row no fan-out targets and a row whose
  /// keys hold no stream ask nothing.
  /// </summary>
  private async Task _rewindIfAFanOutMissedTheRowAsync(ApplyState state, CancellationToken cancellationToken) {
    if (state.LiveFanOutKeys is not { } taken) {
      return;
    }
    var held = _fanOutKeysOf(state.UpdatedModel);
    if (held.Count == 0) {
      return;
    }
    var check = new global::Whizbang.Core.Perspectives.FanOutMissCheck(
      state.StreamId,
      state.PerspectiveName,
      taken.StartOf(held[0]).TenantId,
      state.Events[0].MessageId.Value,
      [.. held.Select(key => {
        var start = taken.StartOf(key);
        // #3154: where the row took the key, as CollectiveReplayStart.Follows reads it: the start's sequence (a snapshot's
        // mark included), so the lookup decides "after the key" by the same rule.
        return new global::Whizbang.Core.Perspectives.FanOutKeyTaken(key, start.StartSequence, start.AfterEventId);
      })],
      (IReadOnlyCollection<Guid>?)state.FoldedFanOuts ?? []);
    _ = await _collectiveReplayApplier!.RewindIfFanOutsMissedAsync(typeof(TModel), check, cancellationToken);
  }

  /// <summary>Where a key the row's event <paramref name="envelope"/> set took its stream: after that event, in its tenant.</summary>
  private static global::Whizbang.Core.Perspectives.CollectiveReplayStart _takenAt(MessageEnvelope<IEvent> envelope) =>
    new(envelope.GetCurrentScope()?.Scope.TenantId, envelope.MessageId.Value, envelope.LocalCommitSequence);

  /// <summary>
  /// Merges into <paramref name="fold"/>, from <paramref name="next"/> on, the fan-outs of each stream a key of
  /// <paramref name="model"/> holds that it had not taken, taken at <paramref name="start"/> (#2621). <paramref name="admit"/>
  /// keeps a fan-out a replay folded already out.
  /// </summary>
  private async Task _mergeTakenFanOutsAsync(
      global::System.Collections.Generic.List<MessageEnvelope<IEvent>> fold,
      int next,
      TModel? model,
      FanOutKeys keys,
      global::Whizbang.Core.Perspectives.CollectiveReplayStart start,
      Func<MessageEnvelope<IEvent>, bool>? admit,
      CancellationToken cancellationToken) {
    // Taken before any merge, so each new key is recorded at this event whatever its merge reads.
    foreach (var key in _fanOutKeysOf(model).Where(key => keys.Take(key, start)).ToList()) {
      await _mergeFanOutsAsync(fold, next, key, start, admit, cancellationToken);
    }
  }

  /// <summary>Merges <paramref name="key"/>'s stream's fan-outs that <paramref name="start"/> follows into <paramref name="fold"/>, from <paramref name="next"/> on.</summary>
  private async Task _mergeFanOutsAsync(
      global::System.Collections.Generic.List<MessageEnvelope<IEvent>> fold,
      int next,
      Guid key,
      global::Whizbang.Core.Perspectives.CollectiveReplayStart start,
      Func<MessageEnvelope<IEvent>, bool>? admit,
      CancellationToken cancellationToken) {
    var remaining = fold.GetRange(next, fold.Count - next);
    var merged = await _collectiveReplayApplier!.InterleaveFanOutsAsync(typeof(TModel), remaining, key, start, cancellationToken);
    fold.RemoveRange(next, remaining.Count);
    if (admit is null) {
      fold.AddRange(merged);
      return;
    }
    // Only the fan-outs this merge brought in are asked about; the events that were already to fold stay.
    var already = new global::System.Collections.Generic.HashSet<MessageEnvelope<IEvent>>(remaining, global::System.Collections.Generic.ReferenceEqualityComparer.Instance);
    fold.AddRange(merged.Where(e => already.Contains(e) || admit(e)));
  }

  /// <summary>
  /// A rebuild or rewind whose last event always purges the row (#1151) discards whatever the events before it
  /// fold, so they are not folded: they count as processed and only the purge is applied. The list is the row's
  /// merged, ordered set (collectives interleaved), so "last" is last for the row, not for the stream.
  /// </summary>
  private IReadOnlyList<MessageEnvelope<IEvent>> _skipToUnconditionalPurge(
      ApplyState state, IReadOnlyList<MessageEnvelope<IEvent>> events) {
    if (events.Count > 1
        && global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current is global::Whizbang.Core.Messaging.ProcessingMode.Rebuild or global::Whizbang.Core.Messaging.ProcessingMode.Replay
        && IsUnconditionalPurge(events[^1].Payload)) {
      state.ProcessedEvents.AddRange(events.Take(events.Count - 1));
      state.EventsProcessed += events.Count - 1;
      return [events[^1]];
    }
    return events;
  }

  /// <summary>Folds one event of a live batch into the apply's state: a collective, a skip or resurrection, or an Apply.</summary>
  private void _foldEvent(
      ApplyState state, MessageEnvelope<IEvent> envelope, bool enableEventSpans, List<string> appliedEventTypes) {
    // Extract event from envelope
    var @event = envelope.Payload;
    var eventTypeName = global::Whizbang.Core.TypeNameFormatter.SimpleName(@event.GetType());

    // Track scope from envelope for perspective upsert
    var envelopeScope = envelope.GetCurrentScope();
    if (envelopeScope?.Scope != null) {
      state.LastScope = envelopeScope.Scope;
    }

    // Create per-event span if enabled
    using var eventActivity = enableEventSpans
      ? WhizbangActivitySource.Tracing.StartActivity(
          $"Apply {eventTypeName}",
          ActivityKind.Internal)
      : null;
    eventActivity?.SetTag("whizbang.perspective.event_type", PerspectiveRunnerTypeNames.SpanTag(@event.GetType()));
    eventActivity?.SetTag("whizbang.perspective.event_id", envelope.MessageId.Value.ToString());
    eventActivity?.SetTag("whizbang.perspective.stream_id", state.StreamId.ToString());

    // Track event type for summary
    appliedEventTypes.Add(eventTypeName);

    if (@event is global::Whizbang.Core.Messaging.ICollectiveEvent) {
      _foldCollective(state, envelope);
      return;
    }
    // A stream event after collectives: the row at the last event is the one this event leaves.
    state.ModelAtLastEvent?.Dispose();
    state.ModelAtLastEvent = null;

    // A purged stream stays purged (issue #1027): an event after the purge is skipped, not applied to an
    // empty model, unless its Apply returns Resurrect. The checkpoint still advances past a skipped event.
    if (state.PendingPurge) {
      _foldOntoPurged(state, envelope);
      return;
    }
    // #3063: a deleted stream skips an event unless its Apply undeletes or starts a new life.
    if (state.Lives is { IsDeleted: true } deletedLives) {
      _foldOntoDeleted(state, deletedLives, envelope);
      return;
    }

    // Apply event to model using perspective's pure Apply method
    if (!_tryApplyLive(state, envelope, eventTypeName, out var appliedModel, out var action)) {
      return;
    }

    // Set span outcome
    eventActivity?.SetTag("whizbang.perspective.action", action.ToString());

    // Handle action from Apply result
    _takeApplyAction(state, envelope, appliedModel, action);
    if (action == global::Whizbang.Core.Perspectives.ModelAction.Undelete) {
      _refuseUndeleteOfALiveStream(state, envelope);
    }

    // IScopeEvent handling: if the event carries a scope change, apply it
    if (@event is global::Whizbang.Core.IScopeEvent scopeEvent) {
      _applyScopeEvent(state, scopeEvent);
    }

    // Track envelope for PostPerspective lifecycle hooks (fire AFTER save completes)
    // Envelope preserved for security context propagation
    state.ProcessedEvents.Add(envelope);

    // Track success
    state.LastSuccessfulEventId = envelope.MessageId.Value;
    state.LastSuccessfulEventAt = _eventTime(envelope);
    state.LastSuccessfulEventType = PerspectiveRunnerTypeNames.Recorded(@event.GetType());
    state.EventsProcessed++;
  }

  /// <summary>
  /// Folds a collective event into the live batch's row (#1931, #1957). Collective events have no per-stream Apply():
  /// during replay/rebuild they are folded into this one row by the in-memory applier (self-referential per WHIZ106).
  /// They were interleaved only in rebuild/rewind mode, so this never runs during live drain. A collective is another
  /// stream's event: it folds into the row but does not move the row's checkpoint, as on the live path, where the
  /// set-based sink never touches a row's cursor (#1931). Its stream may be archived whole, and a cursor naming it would
  /// name an event the hot store does not hold. A purged row has nothing to fold into, and the collective is still not
  /// the row's event, so it moves no checkpoint there either (#1957).
  /// </summary>
  private void _foldCollective(ApplyState state, MessageEnvelope<IEvent> envelope) {
    var updatedModel = state.UpdatedModel;
    if (_collectiveReplayApplier is not null && updatedModel is not null && !state.PendingPurge) {
      // The row at its last event, taken when collectives committed after that event fold into it (#1956): a snapshot
      // this run takes is taken at that event, so it must not hold them, or a rewind from it would fold them again.
      ref var modelAtLastEvent = ref state.ModelAtLastEvent;
      if (modelAtLastEvent is null && _snapshotStore is not null && _snapshotOptions?.Value.Enabled == true) {
        modelAtLastEvent = _toSnapshotJson(updatedModel);
      }
      state.UpdatedModel = (TModel?)_collectiveReplayApplier.ApplyInMemory(
          typeof(TModel), updatedModel, state.StreamId, envelope.Payload);
      state.HasWrittenUpdate = true;
      // #1970: a collective still in flight may yet reach the row live, so this run's snapshot would not say what it holds.
      state.CollectiveInFlight |= _collectiveReplayApplier.IsInFlight(envelope.Payload);
    }
    // #2622: a fan-out a live batch folds again is the sink's to report, not this batch's: it is no event of the row's, so
    // it is not processed here, and the batch's stages and completion name only the row's own events.
    if (envelope.Payload is global::Whizbang.Core.Perspectives.FanOutCollectiveEvent && !_replaying()) {
      // Folded as the sink applied it; one still in flight the sink applies after this write.
      if (!_collectiveReplayApplier!.IsInFlight(envelope.Payload)) {
        (state.FoldedFanOuts ??= []).Add(envelope.MessageId.Value);
      }
      return;
    }
    state.ProcessedEvents.Add(envelope);
    state.EventsProcessed++;
  }

  /// <summary>
  /// An event of a soft-deleted stream (#3063): skipped and counted, unless its Apply returns Undelete, which makes the
  /// deleted record live again and keeps folding from it, or Resurrect, which starts a new life beside it. The Apply sees
  /// the deleted record's model; one that throws is a skip, as on a purged stream. The checkpoint advances either way.
  /// </summary>
  private void _foldOntoDeleted(
      ApplyState state, global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel> lives, MessageEnvelope<IEvent> envelope) {
    var @event = envelope.Payload;
    var deletedModel = lives.DeletedModel!;
    var (applied, action) = _tryApplyOnDeleted(state.Perspective, state.StreamId, deletedModel, envelope);
    var processedAt = state.ProcessedEvents.Count;
    state.ProcessedEvents.Add(envelope);
    state.LastSuccessfulEventId = envelope.MessageId.Value;
    state.LastSuccessfulEventAt = _eventTime(envelope);
    state.EventsProcessed++;
    switch (action) {
      case global::Whizbang.Core.Perspectives.ModelAction.Undelete:
        lives.Undelete(envelope);
        state.LifeId = lives.CurrentLifeId;
        state.UpdatedModel = applied ?? deletedModel;
        break;
      case global::Whizbang.Core.Perspectives.ModelAction.Resurrect:
        state.LifeId = envelope.MessageId.Value;
        lives.NewLife(processedAt, state.LifeId);
        state.UpdatedModel = applied ?? CreateEmptyModel(state.StreamId);
        break;
      default:
        state.DeletedEventsSkipped++;
        return;
    }
    state.HasWrittenUpdate = true;
    state.LastSuccessfulEventType = PerspectiveRunnerTypeNames.Recorded(@event.GetType());
  }

  /// <summary>
  /// Applies an event to a deleted stream's record (#3063). An Apply that throws there is a skip, not a failure: the
  /// record it would have changed is deleted, so the event reads as one that neither undeletes nor starts a new life.
  /// </summary>
  private (TModel? Model, global::Whizbang.Core.Perspectives.ModelAction Action) _tryApplyOnDeleted(
      TPerspective perspective, Guid streamId, TModel deletedModel, MessageEnvelope<IEvent> envelope) {
    try {
      return _applyEvent(perspective, deletedModel, envelope.Payload, envelope.IsFirstInLocalStream);
    } catch (Exception applyEx) when (applyEx is not OperationCanceledException) {
      _logger.LogDebug(
          applyEx,
          "Apply of {EventType} threw on soft-deleted stream {StreamId}; the event is skipped",
          global::Whizbang.Core.TypeNameFormatter.SimpleName(envelope.Payload.GetType()),
          streamId
      );
      return (null, global::Whizbang.Core.Perspectives.ModelAction.None);
    }
  }

  /// <summary>
  /// An event of a purged stream (issue #1027): skipped, unless its Apply returns Resurrect, which recreates the row.
  /// The checkpoint advances past it either way.
  /// </summary>
  private void _foldOntoPurged(ApplyState state, MessageEnvelope<IEvent> envelope) {
    var @event = envelope.Payload;
    var resurrection = _tryResurrect(state.Perspective, state.StreamId, @event, envelope.IsFirstInLocalStream);
    state.ProcessedEvents.Add(envelope);
    state.LastSuccessfulEventId = envelope.MessageId.Value;
    state.LastSuccessfulEventAt = _eventTime(envelope);
    state.EventsProcessed++;
    if (resurrection is null) {
      state.PurgedEventsSkipped++;
      return;
    }
    state.PendingPurge = false;
    state.Resurrected = true;  // An Apply returned Resurrect while the stream was purged
    state.LifeId = envelope.MessageId.Value;
    state.UpdatedModel = resurrection;
    state.HasWrittenUpdate = true;
    state.LastSuccessfulEventType = PerspectiveRunnerTypeNames.Recorded(@event.GetType());
  }

  /// <summary>
  /// Runs the event's Apply on the live batch's model. An Apply that throws is logged and skipped: the checkpoint
  /// advances past the failed event so it isn't retried indefinitely, and false is returned.
  /// </summary>
  private bool _tryApplyLive(
      ApplyState state,
      MessageEnvelope<IEvent> envelope,
      string eventTypeName,
      out TModel? appliedModel,
      out global::Whizbang.Core.Perspectives.ModelAction action) {
    var perspective = state.Perspective;
    try {
      (appliedModel, action) = _applyEvent(perspective, state.UpdatedModel, envelope.Payload, envelope.IsFirstInLocalStream);
      return true;
    } catch (Exception applyEx) {
      _logger.LogError(
          applyEx,
          "Error applying {EventType} to {PerspectiveName} stream {StreamId}, skipping event {EventId}",
          eventTypeName,
          state.PerspectiveName,
          state.StreamId,
          envelope.MessageId.Value
      );
      // Advance checkpoint past the failed event so it isn't retried indefinitely
      state.ProcessedEvents.Add(envelope);
      state.LastSuccessfulEventId = envelope.MessageId.Value;
      state.LastSuccessfulEventAt = _eventTime(envelope);
      state.EventsProcessed++;
      appliedModel = null;
      action = default;
      return false;
    }
  }

  /// <summary>
  /// An Undelete on a live stream (#3063): a reported conflict that changes nothing. Logged and counted, and the event is
  /// processed, so the cursor moves past it.
  /// </summary>
  private void _refuseUndeleteOfALiveStream(ApplyState state, MessageEnvelope<IEvent> envelope) {
    state.UndeleteConflicts++;
    _logger.LogWarning(
        "Undelete of {PerspectiveName} stream {StreamId} by event {EventId} refused: the stream has a live record, so nothing changed",
        state.PerspectiveName,
        state.StreamId,
        envelope.MessageId.Value
    );
  }

  /// <summary>What the live fold does with the model and the action an Apply returned.</summary>
  private static void _takeApplyAction(
      ApplyState state,
      MessageEnvelope<IEvent> envelope,
      TModel? appliedModel,
      global::Whizbang.Core.Perspectives.ModelAction action) {
    switch (action) {
      case global::Whizbang.Core.Perspectives.ModelAction.Delete:
        // #3063: the live record moves aside as a deleted record, keyed by this event and dated at its time, holding the
        // returned model or the current one. A delete with no model on a stream with no record deletes nothing: there is
        // nothing to keep, and storing the scaffolded default would make a record no event made (#1677).
        if (appliedModel is null && !state.HasWrittenUpdate) {
          break;
        }
        state.UpdatedModel = appliedModel ?? state.UpdatedModel;
        state.HasWrittenUpdate = true;
        var deletedLife = state.LifeId ??= envelope.MessageId.Value;
        (state.Lives ??= global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel>.Live(state.ModelLoadedFromDb))
          .Delete(envelope, new DateTimeOffset(_eventTime(envelope), TimeSpan.Zero), state.UpdatedModel!, [.. state.ProcessedEvents, envelope],
            deletedLife);
        break;
      case global::Whizbang.Core.Perspectives.ModelAction.Undelete:
        // A live stream has nothing to undelete: a reported conflict, and nothing changes (_refuseUndeleteOfALiveStream).
        break;
      case global::Whizbang.Core.Perspectives.ModelAction.Purge:
        // Hard delete: Mark for purge, skip upsert. A purge removes every life, so the records this batch moved go too.
        state.PurgedInBatch = true;
        state.Lives = null;
        state.LifeId = null;
        state.PendingPurge = true;
        state.PurgeEventId = envelope.MessageId.Value;  // The event whose Apply purged in this batch
        state.PurgeEventType = PerspectiveRunnerTypeNames.Recorded(envelope.Payload.GetType());  // Reported on the completion (#1151)
        state.UpdatedModel = null;
        break;
      default:
        // Normal update or no-change
        if (appliedModel != null) {
          state.UpdatedModel = appliedModel;
          state.HasWrittenUpdate = true;
          // #3028: the first event that makes the record starts its life.
          state.LifeId ??= envelope.MessageId.Value;
        }
        // else: null model with None = no change.
        // On an existing stream hasWrittenUpdate started true; on a new stream it stays
        // false until an Apply actually returns a model, which gates the final upsert.
        break;
    }
  }

  /// <summary>
  /// The scope an IScopeEvent sets, which forces a scope UPDATE (#1432). A perspective that implements
  /// IPerspectiveScopeFor decides the final scope. The current scope is the one an earlier scope event in this batch
  /// set, else the row's stored scope, never the last message's envelope scope (#1432).
  /// </summary>
  private void _applyScopeEvent(ApplyState state, global::Whizbang.Core.IScopeEvent scopeEvent) {
    var proposedScope = scopeEvent.Scope;
    PerspectiveScope? scopeEventScope;
    if (_traits.HasScopeInterface
        && state.Perspective is global::Whizbang.Core.Perspectives.IPerspectiveScopeFor<TModel> scopePerspective) {
      var currentScope = state.ScopeEventScope ?? state.ApplyRead.Scope ?? new global::Whizbang.Core.Lenses.PerspectiveScope();
      scopeEventScope = scopePerspective.ApplyScope(currentScope, proposedScope);
    } else {
      scopeEventScope = proposedScope;
    }
    state.ScopeEventScope = scopeEventScope;
  }

  /// <summary>
  /// Decides the row write a folded batch makes, before it is made: a purge, a write of the folded model, or nothing;
  /// whether this run ends in a snapshot, and the snapshot taken before the write; the position and scope the row is
  /// written with. Shared by the per-pair write and a prepare, so both write the same row.
  /// </summary>
  private async Task _beginRowWriteAsync(ApplyState state, CancellationToken cancellationToken) {
    state.RowWriteBegun = true;
    var eventsProcessed = state.EventsProcessed;
    var pendingPurge = state.PendingPurge;
    var updatedModel = state.UpdatedModel;
    var hasWrittenUpdate = state.HasWrittenUpdate;
    var lastSuccessfulEventId = state.LastSuccessfulEventId;
    var collectiveInFlight = state.CollectiveInFlight;
    var modelAtLastEvent = state.ModelAtLastEvent;
    // #3063: a batch that moved a record between lives writes each record on its own life; one that ends deleted has no
    // live record to snapshot. A purge in the batch that a resurrect undid removes the deleted records first.
    var (movesLives, endsDeleted) = _livesOf(state);

    // Slice 29 instrumentation: capture SaveModelAndCheckpoint + Flush wall time. A
    // production run measured a much lower than expected events/sec drain despite high
    // concurrency configured - need to know whether DB write or in-memory apply or
    // lifecycle dominates per drain.
    state.SaveStartTicks = _timeProvider.GetTimestamp();
    // Issue #1002: whether this run ends in a snapshot, decided before the write, so a model the write strips in
    // place is serialized before it only when a snapshot is actually due.
    state.LeavesTheRow = _leavesTheRow(state, movesLives);
    var snapshotDue = _snapshotStore is not null && _snapshotOptions?.Value.Enabled == true
        && !pendingPurge && updatedModel is not null && hasWrittenUpdate && lastSuccessfulEventId.HasValue
        && state.EventsSinceSnapshotBefore + eventsProcessed >= _snapshotCadence(_snapshotOptions.Value).Threshold
        && !collectiveInFlight && !endsDeleted;
    state.SnapshotDue = snapshotDue;
    state.RecordedEventsSinceSnapshot = _recordedEvents(state);
    if (pendingPurge) {
      // A stream that began this batch purged and stayed so has no row to remove.
      state.RowWrite = state.PurgeEventId.HasValue ? RowWriteKind.Purge : RowWriteKind.None;
    } else if (!state.LeavesTheRow && updatedModel != null && _writesTheModel(hasWrittenUpdate, movesLives, endsDeleted)) {
      state.CheckpointCommitSequence = _recordedCommitSequence(
          await _commitSequenceOfAsync(lastSuccessfulEventId!.Value, state.BatchState, cancellationToken),
          state.ProcessedEvents,
          state.Rebuilding,
          state.CommitSequenceFloor);
      // #1956: the row at its last event when collectives folded after it, so the snapshot holds none of them.
      // Issue #983: taken before the write, which strips a Split class model's promoted fields in place.
      var snapshotBeforeWrite = snapshotDue ? modelAtLastEvent ?? _snapshotBeforeWrite(updatedModel) : null;
      if (snapshotDue) {
        state.ModelAtLastEvent = null;  // handed to the snapshot write
      }
      state.SnapshotBeforeWrite = snapshotBeforeWrite;
      // #2252: a Split class model's fold, taken before the write strips its promoted fields; null for any other model.
      state.FoldBeforeWrite = state.StoredModel is null ? null : _snapshotBeforeWrite(updatedModel);
      // The model's [InheritScope] decides the scope: OnCreate and Always fields on a new row, the Always
      // fields merged into the row's stored scope on an existing one (#1425).
      state.ScopeWrite = _resolveScopeWrite(state.LastScope, state.ApplyRead, state.ModelLoadedFromDb, state.ScopeEventScope);
      state.RowWrite = movesLives ? RowWriteKind.Lives : RowWriteKind.Upsert;
    } else {
      state.RowWrite = _noModelRowWrite(state);
    }
  }

  /// <summary>
  /// The events applied to the stream since its newest snapshot, this batch's among them (#3360), as a row write that no
  /// snapshot follows records them; null when the perspective takes no snapshots.
  /// </summary>
  private int? _countedEvents(ApplyState state) =>
      _takesSnapshots() ? state.EventsSinceSnapshotBefore + state.EventsProcessed : null;

  /// <summary>
  /// The count a batch's row write records (#3360): zero when a snapshot follows the write, else <see cref="_countedEvents"/>.
  /// A snapshot already known to be deferred, by a collective in flight at the fence's first read, stays due in the row, so
  /// the next drain takes it.
  /// </summary>
  private int? _recordedEvents(ApplyState state) =>
      state.SnapshotDue && state.CollectiveFence is not { Reading.CollectiveInFlight: true } ? 0 : _countedEvents(state);

  /// <summary>
  /// Whether a folded batch writes its model: an Apply produced one, or the batch deleted its record, which keeps the
  /// model it was deleted with (#3063).
  /// </summary>
  private (bool MovesLives, bool EndsDeleted) _livesOf(ApplyState state) =>
      (state.Lives is { Changed: true } || (state.PurgedInBatch && _traits.KeepsLives), state.Lives is { IsDeleted: true });

  /// <summary>
  /// Whether a live batch leaves its stored row as it is: every event is one whose Apply can never change the row, and
  /// nothing else in the batch would (a scope to set, a fan-out folded beside the events, a floor to record).
  /// </summary>
  /// <remarks>
  /// The row then keeps the position of the last event written to it, behind the cursor. That is safe only for these
  /// events: a late event stored before one of them folds onto the row as its replay would, because no Apply of theirs
  /// can answer differently after it. An Apply that returns no change for some rows could, so its batch is written and
  /// the row's position moves past it, which is what sends the late event to a rewind (#1347).
  /// </remarks>
  private bool _leavesTheRow(ApplyState state, bool movesLives) =>
      !movesLives && state.ModelLoadedFromDb && !state.Rebuilding && !state.PendingPurge
      && state.ScopeEventScope is null && _traits.InheritScopeAlways == default
      && state.LiveFanOutKeys is null && state.CommitSequenceFloor is null
      && state.Events.Count > 0 && state.Events.All(e => NeverChangesTheRow(e.Payload));

  private static bool _writesTheModel(bool hasWrittenUpdate, bool movesLives, bool endsDeleted) =>
      hasWrittenUpdate || (movesLives && endsDeleted);

  /// <summary>
  /// The row write of a batch in which no event produced a model (#3081): a rebuild folds the whole stream and is the
  /// truth, so a stored row its fold does not produce is removed; a live batch folds onto the row and never judges it.
  /// </summary>
  private static RowWriteKind _noModelRowWrite(ApplyState state) =>
    state.Rebuilding && state.ModelLoadedFromDb ? RowWriteKind.RemoveStale : RowWriteKind.None;

  /// <summary>Makes the row write <see cref="_beginRowWriteAsync"/> decided, one row at a time: the per-pair write.</summary>
  /// <returns>Whether the row was written or purged.</returns>
  private async Task<bool> _writeRowAsync(ApplyState state, CancellationToken cancellationToken) {
    var streamId = state.StreamId;
    var perspectiveName = state.PerspectiveName;
    if (state.RowWrite == RowWriteKind.Purge) {
      // Hard delete: record the purge FIRST, then remove the row, a crash between the two leaves a marker
      // on a live row (harmless), never a missing row a later event could recreate.
      await _markPurgedAsync(streamId, perspectiveName, state.PurgeEventId, cancellationToken);
      await _perspectiveStore.PurgeAsync(streamId, cancellationToken);
      _logger.LogDebug(
          "Model purged for {PerspectiveName} stream {StreamId}",
          perspectiveName,
          streamId
      );
      return true;
    }
    if (state.RowWrite == RowWriteKind.RemoveStale) {
      await _perspectiveStore.PurgeAsync(streamId, cancellationToken);
      _logger.LogDebug(
          "Rebuild of {PerspectiveName} removed the row of stream {StreamId}: its fold produces no model",
          perspectiveName,
          streamId
      );
      return true;
    }
    if (state.RowWrite == RowWriteKind.None) {
      return false;
    }
    if (state.RowWrite == RowWriteKind.Lives) {
      return await _writeLivesAsync(state, cancellationToken);
    }
    var updatedModel = state.UpdatedModel!;
    var hasWrittenUpdate = state.HasWrittenUpdate;
    var modelLoadedFromDb = state.ModelLoadedFromDb;
    var processedEvents = state.ProcessedEvents;
    var target = new RowWriteTarget(
              modelLoadedFromDb,
              processedEvents,
              state.ScopeWrite,
              state.RowVersion);
    // The store says whether the row was written: its ordering guard can refuse a write quietly, and a row it
    // left untouched is not a changed row (#1342).
    return await SaveModelAndCheckpointAsync(
              streamId,
              perspectiveName,
              updatedModel,
              hasWrittenUpdate,
              _checkpointOf(state),
              target,
              cancellationToken
          );
  }

  /// <summary>
  /// The per-pair write of a batch that moved records between lives (#3063): the deleted records its events reproduce are
  /// removed first, a purge the batch resurrected from removes every deleted record, then each record is written
  /// on its own life, the one that held the live key first. The live record is written with the fold's model and
  /// position; a record the batch deleted with the model it was deleted with, at its deleting event.
  /// </summary>
  /// <returns>True: every record was written, or a refused write threw.</returns>
  private async Task<bool> _writeLivesAsync(ApplyState state, CancellationToken cancellationToken) {
    var streamId = state.StreamId;
    // A record this batch's events delete may already be stored: a rebuild re-derives it, and a batch retried after a
    // crash between its record writes wrote it once already. It is written again from this fold.
    await _perspectiveStore.RemoveDeletedLivesAsync(
        streamId, [.. state.ProcessedEvents.Select(static e => e.MessageId.Value)], cancellationToken);
    if (state.PurgedInBatch) {
      await _perspectiveStore.RemoveDeletedLivesAsync(streamId, deletedIds: null, cancellationToken);
      // A purge removes every earlier life, those archived apart from the stream too (#3063).
      await _perspectiveStore.RemoveArchivedLivesAsync(streamId, cancellationToken);
    }
    var perspectiveName = state.PerspectiveName;
    if (state.Lives is not { } lives) {
      // A purge the batch resurrected from, and no life moved since: the live record is written as ever.
      return await _writeLifeAsync(state, streamId, perspectiveName, null, cancellationToken);
    }
    // #3063: a record the batch reproduces that was archived apart from the stream (a rebuild's) stays archived.
    var writes = lives.Writes(state.ProcessedEvents);
    var archived = await _archivedAmongAsync(streamId, writes, cancellationToken);
    foreach (var (write, removeAfter) in _aroundArchivedLives(writes, archived)) {
      await _writeLifeAsync(state, streamId, perspectiveName, write, cancellationToken);
      await _removeLeftForArchiveAsync(streamId, write, removeAfter, cancellationToken);
    }
    return true;
  }

  /// <summary>
  /// One record write of <see cref="_writeLivesAsync"/>: the live record with the fold's model and position, or a
  /// record the batch deleted with the model it was deleted with, at its deleting event; on its own life when it moves.
  /// Null <paramref name="write"/> is the live record staying live.
  /// </summary>
  private async Task<bool> _writeLifeAsync(
      ApplyState state, Guid streamId, string perspectiveName,
      global::Whizbang.Core.Perspectives.PerspectiveLifeRecordWrite<TModel>? write, CancellationToken cancellationToken) {
    var isLive = write?.IsLive != false;
    var updatedModel = isLive ? state.UpdatedModel! : write!.Model!;
    var producedByApply = !isLive || state.HasWrittenUpdate;
    var modelLoadedFromDb = write is null ? state.ModelLoadedFromDb : write.Life.FromKey is not null;
    var processedEvents = write is null ? state.ProcessedEvents : write.Folded;
    var version = write is { Life.FromKey: null } ? global::Whizbang.Core.Perspectives.PerspectiveRowVersion.Absent : state.RowVersion;
    using var life = write is { } moving && moving.Life.FromKey != moving.Life.ToKey
        ? global::Whizbang.Core.Perspectives.PerspectiveRowLife.Begin(streamId, moving.Life)
        : null;
    // #3028 A.7: a record that leaves the covered set, or comes back, records it in its own write.
    using var absence = _absenceOf(state.ScopeWrite.Scope?.TenantId, perspectiveName, write, []) is { } change
        ? global::Whizbang.Core.Perspectives.CollectiveRowAbsences.Begin(streamId, change)
        : null;
    return await SaveModelAndCheckpointAsync(
        streamId, perspectiveName, updatedModel, producedByApply,
        isLive ? _checkpointOf(state) : _checkpointAt(write!.Closing!, write.LifeId, state.RecordedEventsSinceSnapshot),
        new RowWriteTarget(
              modelLoadedFromDb,
              processedEvents,
              state.ScopeWrite,
              version),
        cancellationToken);
  }

  /// <summary>
  /// The absence a record write records (#3028 addendum A.7): a soft delete of the live record (or of a record the fold
  /// created) is a departure, its undelete a return at the undeleting event. The applies a replay's decisions deferred for
  /// the deleted record (<paramref name="deferred"/>, H43) ride with its departure, onto its open absence. Nothing for a
  /// model with no collective, or a write that keeps the record where it was.
  /// </summary>
  private global::Whizbang.Core.Perspectives.CollectiveRowAbsenceChange? _absenceOf(
      string? tenant, string perspectiveName, global::Whizbang.Core.Perspectives.PerspectiveLifeRecordWrite<TModel>? write,
      IReadOnlyList<Guid> deferred) {
    if (write is null || _collectiveReplayApplier is null) {
      return null;
    }
    var live = global::Whizbang.Core.Perspectives.PerspectiveLives.LiveKey;
    // From the live record, or a record this fold created and deleted (it was never live in its table). A replay's deleted
    // record always departs one of the two ways (a replay never starts from a deleted record: none is snapshotted), so the
    // applies it deferred ride with that departure.
    var departs = write.Life.ToKey != live && (write.Life.FromKey is not { } from || from == live);
    var returns = write.Reopening is not null && write.Life.FromKey != live && write.Life.ToKey == live;
    if (!departs && !returns) {
      return null;
    }
    var model = global::Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(TModel));
    var types = _collectiveReplayApplier.CollectiveEventTypeNamesFor(model);
    if (types.Count == 0) {
      return null;
    }
    // A departing record ends deleted, and only a delete in this fold leaves it there (PerspectiveLifeLedger.Writes skips a
    // record that started deleted and stayed so), so it always carries the event that deleted it.
    return new global::Whizbang.Core.Perspectives.CollectiveRowAbsenceChange(model, types, perspectiveName) {
      Departure = departs
        ? new global::Whizbang.Core.Perspectives.CollectiveAbsenceDeparture(
          global::Whizbang.Core.Perspectives.CollectiveAbsenceKind.SoftDeleted, write.LifeId.GetValueOrDefault(),
          tenant, write.Closing!.MessageId.Value, write.Closing.LocalCommitSequence)
        : null,
      ReturnEventId = write.Reopening?.MessageId.Value,
      Deferred = deferred,
    };
  }

  /// <summary>
  /// The return check of a replay that makes a record of a model with collectives where there was none (#3028 H38): a
  /// record away from its table (archived, dropped or evicted) is back, at the event it left on. Null for any other write.
  /// A record that left its table has history, so a fold that finds it missing wakes it through a replay
  /// (<see cref="_resurrectEvictedRowAsync"/>), and only that replay's write checks; a live write that makes a record
  /// makes a new one, and pays nothing.
  /// </summary>
  private global::Whizbang.Core.Perspectives.CollectiveRowAbsenceChange? _recreationOf(string perspectiveName, bool creates) {
    if (!creates || _collectiveReplayApplier is null) {
      return null;
    }
    var model = global::Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(TModel));
    var types = _collectiveReplayApplier.CollectiveEventTypeNamesFor(model);
    return types.Count == 0
      ? null
      : new global::Whizbang.Core.Perspectives.CollectiveRowAbsenceChange(model, types, perspectiveName) { Recreates = true };
  }

  /// <summary>
  /// The position a record deleted by <paramref name="closing"/> is written at: that event's (#3063). It keeps the events
  /// counted toward the stream's next snapshot (#3360), which an undelete goes on from.
  /// </summary>
  private static RowCheckpoint _checkpointAt(MessageEnvelope<IEvent> closing, Guid? lifeId, int? eventsSinceSnapshot) =>
      new(
          closing.MessageId.Value,
          PerspectiveRunnerTypeNames.Recorded(closing.Payload.GetType()),
          closing.LocalCommitSequence,
          _eventTime(closing),
          lifeId,
          eventsSinceSnapshot);

  /// <summary>
  /// Logs and counts what a deleted stream did (#3063): the events it skipped
  /// (whizbang.perspective.deleted_events_skipped) and the undeletes a live stream refused
  /// (whizbang.perspective.undelete_conflicts).
  /// </summary>
  private void _reportLives(string perspectiveName, Guid streamId, int skipped, int conflicts) {
    var metrics = skipped + conflicts == 0 ? null : _serviceProvider.GetService<PerspectiveMetrics>();
    var tag = new KeyValuePair<string, object?>("perspective_name", perspectiveName);
    if (skipped > 0) {
      _logger.LogInformation(
          "Skipped {SkippedCount} event(s) for {PerspectiveName} stream {StreamId}: its record was soft-deleted and no Apply undeleted it or started a new life",
          skipped,
          perspectiveName,
          streamId
      );
      metrics?.DeletedEventsSkipped.Add(skipped, tag);
    }
    if (conflicts > 0) {
      metrics?.UndeleteConflicts.Add(conflicts, tag);
    }
  }

  /// <summary>
  /// Prepares the row write <see cref="_writeRowAsync"/> would make, for the batch's write sink: the same metadata, row
  /// start, physical values and Split stripping, handed to the store's preparation instead of its upsert. Null when the
  /// store cannot prepare it. Called only for a model an Apply produced, which the write guard always admits.
  /// </summary>
  private async Task<global::Whizbang.Core.Perspectives.PendingPerspectiveWrite?> _prepareRowWriteAsync(
      ApplyState state, CancellationToken cancellationToken) {
    var streamId = state.StreamId;
    var (metadata, rowStartedAt) = await _rowWriteStartAsync(
        streamId, _checkpointOf(state), state.ModelLoadedFromDb, state.ProcessedEvents, cancellationToken);
    using var rowStart = global::Whizbang.Core.Perspectives.PerspectiveRowStart.Begin(streamId, rowStartedAt);
    return _prepareRowWrite(
        streamId, state.UpdatedModel!, metadata, state.ScopeWrite.Scope, state.ScopeWrite.ForceUpdate, state.RowVersion);
  }

  /// <summary>
  /// What follows the row write: forget a purge a resurrection undid, rewind a batch the ordering guard refused (#1608),
  /// flush, snapshot, fire the detached post-perspective stage and return the completion. The end of the per-pair path
  /// and of a completion.
  /// </summary>
  private async Task<PerspectiveCursorCompletion> _finishApplyAsync(
      ApplyState state, bool rowChanged, CancellationToken cancellationToken) {
    var streamId = state.StreamId;
    var perspectiveName = state.PerspectiveName;
    var eventsProcessed = state.EventsProcessed;
    var lastSuccessfulEventId = state.LastSuccessfulEventId;
    var snapshotBeforeWrite = state.SnapshotBeforeWrite;
    var modelAtLastEvent = state.ModelAtLastEvent;
    state.SnapshotBeforeWrite = null;  // owned here from now on
    state.ModelAtLastEvent = null;
    using var foldBeforeWrite = state.FoldBeforeWrite;
    state.FoldBeforeWrite = null;
    // Why a rebuild that folded events left the row untouched (#2252)
    var unchangedReason = global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported;

    // Unit of Work: Save model + checkpoint ONCE at end
    if (eventsProcessed > 0) {
      (var settledRewound, unchangedReason) = await _settleLiveWriteAsync(
          state, rowChanged, foldBeforeWrite, snapshotBeforeWrite, modelAtLastEvent, cancellationToken);
      if (settledRewound is { } rewound) {
        return rewound;
      }
      _reportPurgedEventsSkipped(perspectiveName, streamId, state.PurgedEventsSkipped);
      _reportLives(perspectiveName, streamId, state.DeletedEventsSkipped, state.UndeleteConflicts);

      // CRITICAL: Explicitly flush all changes to ensure data is committed and queryable
      // PostgresUpsertStrategy.UpsertPerspectiveRowAsync() calls SaveChangesAsync() internally,
      // but we need to ensure the same DbContext is flushed before PostPerspectiveInline fires.
      // PostPerspectiveInline guarantees data is persisted and immediately queryable.
      await _perspectiveStore.FlushAsync(cancellationToken);
      _logSaveTime(state);
      await _rewindIfAFanOutMissedTheRowAsync(state, cancellationToken);

      _logger.LogDebug(
          "Successfully processed {EventCount} events for {PerspectiveName} stream {StreamId}, checkpoint: {CheckpointEventId}",
          eventsProcessed,
          perspectiveName,
          streamId,
          lastSuccessfulEventId
      );

      if (_liveSnapshotMayFollow(state)) {
        snapshotBeforeWrite = await _snapshotLiveRowAsync(state, snapshotBeforeWrite, cancellationToken);
      }
      snapshotBeforeWrite?.Dispose(); // not due this run
      modelAtLastEvent?.Dispose(); // not handed to the snapshot write

      _firePostPerspectiveDetached(state);
    }

    // CRITICAL: Wait for all background async lifecycle tasks to complete before returning
    // This ensures async stages (PrePerspectiveDetached, PostPerspectiveDetached) actually execute
    // even under thread pool exhaustion. Without this, Task.Run might not execute due to
    // thread pool saturation, causing lifecycle receptors to never fire.
    await _detachedStagesEndedAsync(state, cancellationToken);

    var resultStatus = eventsProcessed > 0 ? PerspectiveProcessingStatus.Completed : PerspectiveProcessingStatus.None;

    return new PerspectiveCursorCompletion {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      PerspectiveType = typeof(TPerspective),
      // The last successful event starts at the cursor the batch was read after, so it already falls back to it.
      LastEventId = lastSuccessfulEventId ?? Guid.Empty,
      Status = resultStatus,
      EventsProcessed = eventsProcessed,
      RowChanged = rowChanged,
      UnchangedReason = unchangedReason,
      ProcessedEventIds = [.. state.Events.Select(e => e.MessageId.Value)],
      PurgedBy = state.PendingPurge && state.PurgeEventId.HasValue ? state.PurgeEventType : null,
      // #2933: the commit sequence the row records when it is not the last event's own, so the worker's cursor holds it.
      LastCommitSequence = state.CommitSequenceFloor is null ? null : state.CheckpointCommitSequence,
    };
  }

  /// <summary>
  /// What a batch that applied events makes of its row write: the purge a written resurrection undoes is forgotten, a
  /// refused rebuild write says why (#2252), and a refused live write is rewound (#1608), whose completion is returned
  /// in place of this one. A batch that wrote nothing because no event produced a model reports that (#2252).
  /// </summary>
  private async ValueTask<(PerspectiveCursorCompletion? Rewound, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason Reason)> _settleLiveWriteAsync(
      ApplyState state,
      bool rowChanged,
      JsonDocument? foldBeforeWrite,
      JsonDocument? snapshotBeforeWrite,
      JsonDocument? modelAtLastEvent,
      CancellationToken cancellationToken) {
    if (state.RowWrite is not (RowWriteKind.Upsert or RowWriteKind.Lives)) {
      // No event produced a model, so there was nothing to write (#2252); a purge, and a rebuild's removal of a stale row
      // (#3081), report nothing: the row changed.
      return (null, state.PendingPurge || state.RowWrite == RowWriteKind.RemoveStale
          ? global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported
          : global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.NoModel);
    }
    var streamId = state.StreamId;
    var perspectiveName = state.PerspectiveName;
    // Forget the purge only once the resurrected row is written.
    if (rowChanged && state.Resurrected && state.StartedPurged) {
      await _clearPurgeAsync(streamId, perspectiveName, cancellationToken);
    }
    // A rebuild's write the ordering guard refused, whether made per pair or by the batch write (#2252).
    var unchangedReason = !rowChanged && state.Rebuilding
        ? _readRefusedRebuildWrite(foldBeforeWrite, state.UpdatedModel!, state.StoredModel)
        : global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported;
    // A live write the ordering guard refused folded this batch onto a row that is already past it: the row
    // holds a later event and lacks these (#1608). Reporting the batch applied would retire its work rows with
    // nothing left pending to repair the row, so the stream is re-folded from its earliest event in the batch
    // instead, exactly as for an event below the row's recorded position (#1347). A rebuild's refusal stands:
    // it already folded the whole stream.
    if (rowChanged || state.Rebuilding || state.ProcessedEvents.Count == 0) {
      return (null, unchangedReason);
    }
    snapshotBeforeWrite?.Dispose();
    modelAtLastEvent?.Dispose();
    await _detachedStagesEndedAsync(state, cancellationToken);
    var earliest = global::Whizbang.Core.Perspectives.ReplayEventOrder.Order(
        state.ProcessedEvents, await _streamOrderRuleAsync(cancellationToken))[0];
    _logger.LogWarning(
        "[diag.write.refused] {PerspectiveName} stream {StreamId}: the row is past the batch starting at event {EventId}; rewinding so the batch is folded rather than reported applied",
        perspectiveName,
        streamId,
        earliest.MessageId.Value);
    return (await _rewindAndRunCoreAsync(
        streamId, perspectiveName, earliest.MessageId.Value, earliest.LocalCommitSequence, cancellationToken), unchangedReason);
  }

  /// <summary>
  /// Slice 29 instrumentation: the SaveModelAndCheckpoint + Flush wall time, at Debug, for a slow write or a large batch.
  /// A production run measured a much lower than expected events/sec drain despite high concurrency configured, and this
  /// says whether the DB write, the in-memory apply or the lifecycle dominates per drain.
  /// </summary>
  private void _logSaveTime(ApplyState state) {
    if (!_logger.IsEnabled(LogLevel.Debug)) {
      return;
    }
    var eventsProcessed = state.EventsProcessed;
    var saveMs = _timeProvider.GetElapsedTime(state.SaveStartTicks).TotalMilliseconds;
    if (saveMs > 50 || eventsProcessed >= 10) {
      _logger.LogDebug(
        "PERF SaveModelAndCheckpoint {PerspectiveName} stream {StreamId}: {EventCount} events in {SaveMs:F1}ms ({MsPerEvent:F2}ms/evt)",
        state.PerspectiveName, state.StreamId, eventsProcessed, saveMs, saveMs / eventsProcessed);
    }
  }

  /// <summary>
  /// Whether a snapshot may follow a live batch's write: snapshots are on, and the batch left a row an Apply produced at
  /// a checkpoint. Require hasWrittenUpdate: a batch of pure ApplyResult.None() on a new stream produces no persisted
  /// row, so there's nothing to snapshot.
  /// </summary>
  private bool _liveSnapshotMayFollow(ApplyState state) =>
      _snapshotStore is not null && _snapshotOptions?.Value.Enabled == true
      && !state.PendingPurge && !state.LeavesTheRow && state.UpdatedModel is not null && state.HasWrittenUpdate
      && state.LastSuccessfulEventId.HasValue && state.Lives is not { IsDeleted: true };

  /// <summary>
  /// Counts the batch toward its stream's snapshot cadence and, when a snapshot is due, takes it (#1002, #1963,
  /// #2456). Returns the snapshot taken before the write when it was not handed to the store, for the caller to dispose.
  /// Called only when <see cref="_liveSnapshotMayFollow"/> holds, so a run with snapshots off allocates nothing here.
  /// </summary>
  private async ValueTask<JsonDocument?> _snapshotLiveRowAsync(
      ApplyState state, JsonDocument? snapshotBeforeWrite, CancellationToken cancellationToken) {
    var streamId = state.StreamId;
    var perspectiveName = state.PerspectiveName;
    var snapshotDue = state.SnapshotDue;
    // The cadence is the perspective's own (_snapshotCadence); whether this run is due was decided before the write.
    var snapshotRetention = _snapshotCadence(_snapshotOptions!.Value).Retention;
    _eventsSinceLastSnapshot[streamId] = state.EventsSinceSnapshotBefore + state.EventsProcessed;
    if (snapshotDue) {
      // #1963: the collectives mark this snapshot records, or a deferral when a collective of the row moved across
      // the fence's two reads. A deferred snapshot stays due: the count is not reset, so the next apply takes it. #3360:
      // one deferred only by the read after the write stays due for this runner alone, because the row was written with
      // the count started again; a later drain takes it within one more interval.
      var collectiveMark = state.CollectiveFence is { } fenceBefore
          ? await _collectiveMarkAfterWriteAsync(fenceBefore, perspectiveName, streamId, cancellationToken)
          : new CollectiveMark(Deferred: false, ThroughSequence: null);
      if (collectiveMark.Deferred) {
        return snapshotBeforeWrite;
      }
      if (await _cadenceSnapshotSlotTakenAsync(streamId, perspectiveName, cancellationToken)) {
        // #2456: the boundary snapshot keeps the slot; the count restarts so the slot is not asked again every batch.
        _eventsSinceLastSnapshot.TryRemove(streamId, out _);
        return snapshotBeforeWrite;
      }
      await _createLiveSnapshotAsync(state, snapshotBeforeWrite, collectiveMark.ThroughSequence, snapshotRetention, cancellationToken);
      return null; // handed to the store
    }
    return snapshotBeforeWrite;
  }

  /// <summary>
  /// Writes a live batch's snapshot and prunes the stream's older ones. Slice 26.11: resolve commit_sequence for the
  /// snapshot anchor so subsequent rewinds can locate the snapshot by commit_sequence (deterministic) rather than event_id
  /// (subject to UUIDv7 generation-time race). Null is OK: the commit-sequence-anchored lookup falls back to
  /// event_id-anchored on miss.
  /// </summary>
  private async Task _createLiveSnapshotAsync(
      ApplyState state, JsonDocument? snapshotBeforeWrite, long? collectivesThroughSequence, int snapshotRetention,
      CancellationToken cancellationToken) {
    var streamId = state.StreamId;
    var perspectiveName = state.PerspectiveName;
    var updatedModel = state.UpdatedModel!;
    // #2379: taken at the event with the highest version the row holds, so the snapshot's version names the
    // events it holds (every one up to it); the last event applied can sit lower when ids and versions disagree.
    var snapshotAt = new LastInStream();
    foreach (var applied in state.ProcessedEvents) {
      snapshotAt.Offer(applied);
    }
    var snapshotEventId = snapshotAt.Position ?? state.LastSuccessfulEventId!.Value;
    var snapshotCommitSequence = await _eventStore.GetCommitSequenceAsync(
        snapshotEventId, cancellationToken);
    // #3028 I5: the row holds every stamp but those anchored at its last event, which an apply recorded after this write.
    var stampMark = await _stampMarkAsync(streamId, state.LastSuccessfulEventId, cancellationToken);
    await _writeCadenceSnapshotAsync(
        streamId, perspectiveName,
        new CadenceSnapshot(snapshotEventId, snapshotCommitSequence, snapshotBeforeWrite ?? _toSnapshotJson(updatedModel), collectivesThroughSequence,
          stampMark),
        snapshotRetention, cancellationToken);
    _eventsSinceLastSnapshot.TryRemove(streamId, out _);
  }

  /// <summary>
  /// Fires the PostPerspectiveDetached lifecycle hooks AFTER perspective data is flushed, one per applied event with a
  /// receptor, each started on its own thread and handed to the batch's background tasks.
  /// </summary>
  /// <remarks>
  /// PostPerspectiveDetached is for early, non-blocking notification (data committed but checkpoint not yet saved).
  /// PostPerspectiveInline fires LATER in PerspectiveWorker after checkpoint commits (guarantees both data + checkpoint
  /// are committed). ReceptorInvoker.InvokeAsync() handles ALL security context setup internally. Slice 30A's runtime
  /// registry is resolved once for the loop; singleton lookup is cheap. Falls back to the static check when the registry
  /// isn't registered.
  /// </remarks>
  private void _firePostPerspectiveDetached(ApplyState state) {
    var streamId = state.StreamId;
    var lastSuccessfulEventId = state.LastSuccessfulEventId;
    var postRuntimeReceptorRegistry = _serviceProvider.GetService<global::Whizbang.Core.Messaging.IReceptorRegistry>();
    foreach (var envelope in state.ProcessedEvents) {
      // Slice 30A - gate the per-event PostPerspectiveDetached OS-thread spawn on the
      // receptor registry. Production PERF data showed per-event spawn cost dominates
      // multi-event drains: e.g. a 44-event batch would otherwise spawn 44 dedicated
      // OS threads even when no Post receptor is registered for the perspective's
      // event types. The HasReceptors lookup is a HashSet contains check (~50 ns) vs
      // the ~5-10 ms thread spawn it replaces. Consults both registries so runtime
      // registrations (integration-test waits) still fire - see PrePerspective gate
      // for the same rationale.
      var envelopeType = envelope.Payload.GetType();
      var envelopeTypeName = PerspectiveRunnerTypeNames.ReceptorKey(envelopeType);
      if (!(postRuntimeReceptorRegistry?.GetReceptorsFor(envelopeType, LifecycleStage.PostPerspectiveDetached).Count > 0)
          && !global::Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.HasReceptors(LifecycleStage.PostPerspectiveDetached, envelopeTypeName)) {
        continue;
      }
      var context = new LifecycleExecutionContext {
        CurrentStage = LifecycleStage.PostPerspectiveDetached,
        StreamId = streamId,
        PerspectiveType = typeof(TPerspective),
        EventId = envelope.MessageId.Value,
        LastProcessedEventId = lastSuccessfulEventId,
        ProcessingMode = global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current
      };

      // Fire ASYNC hooks (non-blocking - for early notification before checkpoint commits).
      // Use BackgroundStageDispatch.StartLongRunning (dedicated thread) instead of Task.Run
      // for the same reason as PrePerspectiveDetached - under heavy parallel load,
      // pooled-thread Task.Run continuations get starved and the awaiting Task.WhenAll
      // hangs past the test deadline.
      _startDetachedStage(state, [envelope], context);
    }
  }

  /// <summary>
  /// The partial-success path of a failed apply: saves the row up to the last event that applied, so the checkpoint
  /// moves past what was folded. The caller rethrows the failure; a failure of this save is thrown in its place.
  /// </summary>
  /// <remarks>
  /// Only a fold that stopped part-way has progress to save (#2805). Once the batch's row write has begun, the failure
  /// is the write's (a rejected row, a fence lock refused for any reason, a failed flush, an ownership change): nothing in
  /// the batch is applied, so nothing is saved and the row keeps the stamp of the last event that was written. A second
  /// write here would stamp the row at an event whose write failed, from a model the failed write may have stripped in
  /// place, and the idempotency filter would then drop that event as already applied on every later run.
  /// </remarks>
  /// <docs>fundamentals/perspectives/apply-exactly-once#a-failed-write-is-never-checkpointed</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseFailedWriteTests.cs</tests>
  [SuppressMessage("Major Code Smell", "S2139:Exceptions should be either logged or rethrown but not both", Justification = "The worker that receives the rethrown save failure retries and dead-letters the batch; this Warning is the one line that says the partial-progress save, not the apply, failed (#1976)")]
  private async Task _savePartialProgressAsync(ApplyState state, Exception ex, CancellationToken cancellationToken) {
    var streamId = state.StreamId;
    var perspectiveName = state.PerspectiveName;
    var lastProcessedEventId = state.LastProcessedEventId;
    var lastSuccessfulEventId = state.LastSuccessfulEventId;
    var eventsProcessed = state.EventsProcessed;
    var updatedModel = state.UpdatedModel;
    var hasWrittenUpdate = state.HasWrittenUpdate;
    var processedEvents = state.ProcessedEvents;
    var rebuilding = state.Rebuilding;
    var lastScope = state.LastScope;
    var applyRead = state.ApplyRead;
    var modelLoadedFromDb = state.ModelLoadedFromDb;
    var scopeEventScope = state.ScopeEventScope;
    var lastSuccessfulEventType = state.LastSuccessfulEventType;
    var lastSuccessfulEventAt = state.LastSuccessfulEventAt;
    var rowVersion = state.RowVersion;

    if (state.RowWriteBegun) {
      // #1976: rethrown to the worker, which retries the batch and dead-letters it at the bound, so a Warning.
      _logger.LogWarning(
          ex,
          "[diag.write.failed] {PerspectiveName} stream {StreamId}: the row write of {EventCount} events failed; nothing is checkpointed and the batch is retried from {CheckpointEventId}",
          perspectiveName,
          streamId,
          eventsProcessed,
          lastProcessedEventId
      );
      return;
    }

    // Partial success: save checkpoint up to last successful event
    if (lastSuccessfulEventId is { } successful && lastProcessedEventId != successful) {
      _logger.LogWarning(
          ex,
          "Error processing events for {PerspectiveName} stream {StreamId} after {EventCount} events. Saving partial progress to checkpoint {CheckpointEventId}",
          perspectiveName,
          streamId,
          eventsProcessed,
          lastSuccessfulEventId
      );

      try {
        // Only save if we have a model AND Apply has produced one (skip if purge was pending
        // or the only events were ApplyResult.None() on a new stream)
        if (updatedModel != null && hasWrittenUpdate) {
          var partialCheckpointCommitSequence = _recordedCommitSequence(
              await _eventStore.GetCommitSequenceAsync(successful, cancellationToken),
              processedEvents,
              rebuilding,
              state.CommitSequenceFloor);
          var partialScopeWrite = _resolveScopeWrite(lastScope, applyRead, modelLoadedFromDb, scopeEventScope);
          var partialTarget = new RowWriteTarget(
              modelLoadedFromDb,
              processedEvents,
              partialScopeWrite,
              rowVersion);
          await SaveModelAndCheckpointAsync(
              streamId,
              perspectiveName,
              updatedModel,
              hasWrittenUpdate,
              new RowCheckpoint(
                  successful, _checkpointType(lastSuccessfulEventType), partialCheckpointCommitSequence,
                  _checkpointTime(lastSuccessfulEventAt), state.LifeId, _countedEvents(state)),
              partialTarget,
              cancellationToken
          );
        }
      } catch (Exception saveEx) {
        // #1976: rethrown to the worker, which retries the batch and dead-letters it at the bound, so a Warning.
        _logger.LogWarning(
            saveEx,
            "Failed to save partial progress for {PerspectiveName} stream {StreamId}",
            perspectiveName,
            streamId
        );
        // Re-throw - we couldn't save partial progress
        throw;
      }
    } else {
      // #1976: rethrown to the worker, which retries the batch and dead-letters it at the bound, so a Warning.
      _logger.LogWarning(
          ex,
          "Error processing first event for {PerspectiveName} stream {StreamId}, no progress to save",
          perspectiveName,
          streamId
      );
    }
  }

  /// <summary>
  /// Applies an event to the model using the perspective's synchronous Apply method.
  /// AOT-compatible: uses switch statement instead of reflection.
  /// Apply methods are pure functions that return new model state and optional action.
  /// The event's facts (<see cref="global::Whizbang.Core.Perspectives.ApplyContext"/>) are current for the Apply and
  /// restored when it returns or throws (#1878).
  /// </summary>
  /// <returns>Tuple of (model, action) where action indicates Delete/Purge/None.</returns>
  private (TModel?, global::Whizbang.Core.Perspectives.ModelAction) _applyEvent(
      TPerspective perspective,
      TModel? currentModel,
      IEvent @event,
      bool isFirstEventInStream) {

    using var applyContext = global::Whizbang.Core.Perspectives.ApplyContext.Enter(isFirstEventInStream);
    return ApplyEventCore(perspective, currentModel, @event);
  }

  /// <summary>
  /// Applies an event to a purged stream (issue #1027). Returns the model to recreate the row with when the
  /// Apply returned <see cref="global::Whizbang.Core.Perspectives.ModelAction.Resurrect"/> with a model; null
  /// means the event is skipped. The Apply sees an empty model, as on a new stream, and its result is discarded
  /// unless it resurrects. An Apply that throws on a purged stream is a skip, not a failure: the row it would
  /// have changed is gone.
  /// </summary>
  private TModel? _tryResurrect(
      TPerspective perspective,
      Guid streamId,
      IEvent @event,
      bool isFirstEventInStream) {
    try {
      var (model, action) = _applyEvent(perspective, CreateEmptyModel(streamId), @event, isFirstEventInStream);
      return action == global::Whizbang.Core.Perspectives.ModelAction.Resurrect ? model : null;
    } catch (Exception applyEx) when (applyEx is not OperationCanceledException) {
      _logger.LogDebug(
          applyEx,
          "Apply of {EventType} threw on purged stream {StreamId}; the event is skipped",
          global::Whizbang.Core.TypeNameFormatter.SimpleName(@event.GetType()),
          streamId
      );
      return null;
    }
  }

  /// <summary>The purge markers, when a driver registered them; without them a purge is honored within its batch only.</summary>
  private global::Whizbang.Core.Perspectives.IPerspectivePurgeMarkerStore? _purgeMarkers =>
      _serviceProvider.GetService<global::Whizbang.Core.Perspectives.IPerspectivePurgeMarkerStore>();

  /// <summary>
  /// The purge probe of a missing row: false for a stream the batch knows is new, the batch's answer where it has one,
  /// and otherwise the stream's own query.
  /// </summary>
  private async Task<bool> _isPurgedForApplyAsync(
      Guid streamId, string perspectiveName, global::Whizbang.Core.Perspectives.IPerspectiveBatchState? batchState,
      CancellationToken cancellationToken) {
    if (batchState is not null) {
      if (batchState.IsKnownNew(streamId, perspectiveName)) {
        return false;
      }
      if (_purgeMarkers is { } markers
          && await batchState.IsPurgedAsync(markers, streamId, perspectiveName, cancellationToken) is { } batched) {
        return batched;
      }
    }
    return await _isPurgedAsync(streamId, perspectiveName, cancellationToken);
  }

  /// <summary>
  /// The history probe of a missing row of a perspective whose rows can be evicted: false for a stream the batch knows
  /// is new, the batch's answer where it has one, and otherwise the stream's own query.
  /// </summary>
  private async Task<bool> _hasHistoryBeforeAsync(
      Guid streamId, string perspectiveName, Guid beforeEventId,
      global::Whizbang.Core.Perspectives.IPerspectiveBatchState? batchState, CancellationToken cancellationToken) {
    if (batchState is not null) {
      if (batchState.IsKnownNew(streamId, perspectiveName)) {
        return false;
      }
      if (await batchState.HasHistoryBeforeAsync(
              _eventStore, streamId, perspectiveName, beforeEventId, _handledEventTypes, cancellationToken) is { } batched) {
        return batched;
      }
    }
    return await _eventStore.HasStreamEventsBeforeAsync(streamId, beforeEventId, _handledEventTypes, cancellationToken);
  }

  /// <summary>
  /// The commit sequence the row's write records for its last applied event: the batch's one read for all its pairs
  /// where it planned this event (#2246), otherwise the event's own read.
  /// </summary>
  private async Task<long?> _commitSequenceOfAsync(
      Guid eventId, global::Whizbang.Core.Perspectives.IPerspectiveBatchState? batchState, CancellationToken cancellationToken) {
    if (batchState is not null
        && await batchState.CommitSequenceOfAsync(_eventStore, eventId, cancellationToken) is { } batched) {
      return batched.Value;
    }
    return await _eventStore.GetCommitSequenceAsync(eventId, cancellationToken);
  }

  private async Task<bool> _isPurgedAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken) {
    var markers = _purgeMarkers;
    return markers is not null && await markers.IsPurgedAsync(streamId, perspectiveName, cancellationToken);
  }

  private async Task _markPurgedAsync(Guid streamId, string perspectiveName, Guid? purgeEventId, CancellationToken cancellationToken) {
    var markers = _purgeMarkers;
    if (markers is not null) {
      await markers.MarkPurgedAsync(streamId, perspectiveName, purgeEventId, cancellationToken);
    }
  }

  private async Task _clearPurgeAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken) {
    var markers = _purgeMarkers;
    if (markers is not null) {
      await markers.ClearAsync(streamId, perspectiveName, cancellationToken);
    }
  }

  /// <summary>Logs and counts the events a purged stream skipped (whizbang.perspective.purged_events_skipped).</summary>
  private void _reportPurgedEventsSkipped(string perspectiveName, Guid streamId, int skipped) {
    if (skipped == 0) {
      return;
    }
    _logger.LogInformation(
        "Skipped {SkippedCount} event(s) for {PerspectiveName} stream {StreamId}: the stream was purged and no Apply resurrected it",
        skipped,
        perspectiveName,
        streamId
    );
    _serviceProvider.GetService<PerspectiveMetrics>()?.PurgedEventsSkipped.Add(
        skipped, new KeyValuePair<string, object?>("perspective_name", perspectiveName));
  }

  /// <summary>
  /// Why a rebuild's write was refused (#2252): the fold compared with the row as it was stored, both serialized by the
  /// snapshot serializer. Equal documents mean the read model was already right. A Split class model's fold is the
  /// document taken before the write stripped its promoted fields.
  /// </summary>
  private static global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason _readRefusedRebuildWrite(
      JsonDocument? foldBeforeWrite, TModel folded, TModel? stored) {
    if (stored is null) {
      return global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.WriteRefused;
    }
    using var foldAfter = foldBeforeWrite is null ? _toSnapshotJson(folded) : null;
    using var storedDocument = _toSnapshotJson(stored);
    return global::Whizbang.Core.Perspectives.PerspectiveRowUnchanged.OfRefusedWrite(foldBeforeWrite ?? foldAfter, storedDocument);
  }

  /// <summary>
  /// Moves the replay frontier (max event id, max local commit sequence) past an envelope.
  /// </summary>
  /// <summary>
  /// The commit sequence a fold records as its position. A live apply records its last event's; a rebuild records
  /// the highest among the events it folded (#1352), as the rewind's frontier does. A rebuild folds a stream in
  /// version order, and where rows were stamped after the fact the last version can carry the lowest commit sequence
  /// on the stream: recording it would put the row's position below events it already folded, and the store's
  /// ordering guard refuses a write whose position sits below the stored one, so the corrected row was never written.
  /// </summary>
  private static long? _recordedCommitSequence(
      long? lastEventsCommitSequence,
      List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> folded,
      bool rebuilding,
      long? floor) {
    if (!rebuilding) {
      // #2933: a batch that applied an event after the row in the stream's order, stored below it, records no less than
      // the row did: every event at or below the row's commit sequence is still applied.
      return floor > lastEventsCommitSequence ? floor : lastEventsCommitSequence;
    }
    var highest = lastEventsCommitSequence;
    foreach (var envelope in folded) {
      if (envelope.LocalCommitSequence is long seq && (highest is null || seq > highest.Value)) {
        highest = seq;
      }
    }
    return highest;
  }

  /// <summary>
  /// The id frontier of a replay's row (#2519): the higher of the frontier of the events it replayed and the floor's
  /// event, which the restored snapshot holds; the replayed frontier alone for a replay from the stream's start.
  /// </summary>
  private static Guid _idFrontierWithFloor(Guid replayedFrontier, Guid? floorEventId) =>
    floorEventId is Guid floor && string.CompareOrdinal(floor.ToString("D"), replayedFrontier.ToString("D")) > 0
      ? floor
      : replayedFrontier;

  private static (Guid? EventId, long? CommitSequence) _advanceFrontier(
      Guid? frontierEventId,
      long? frontierCommitSequence,
      MessageEnvelope<IEvent> envelope) {
    if (frontierEventId is null || string.CompareOrdinal(
          envelope.MessageId.Value.ToString("D"), frontierEventId.Value.ToString("D")) > 0) {
      frontierEventId = envelope.MessageId.Value;
    }
    if (envelope.LocalCommitSequence is long seq
        && (frontierCommitSequence is null || seq > frontierCommitSequence.Value)) {
      frontierCommitSequence = seq;
    }
    return (frontierEventId, frontierCommitSequence);
  }


  /// <summary>
  /// When an event happened, for the checkpoint it moves: its last hop's time, or now for an event that carries no hop.
  /// One rule for every fold (#2469).
  /// </summary>
  private static DateTime _eventTime(MessageEnvelope<IEvent> envelope) =>
      envelope.Hops is { Count: > 0 } ? envelope.Hops[^1].Timestamp.UtcDateTime : DateTime.UtcNow;

  /// <summary>The event type a row write records: the last applied event's, or empty when no event set one.</summary>
  private static string _checkpointType(string? lastSuccessfulEventType) => lastSuccessfulEventType ?? string.Empty;

  /// <summary>The time a row write records: the last applied event's, or now when no event set one.</summary>
  private static DateTime _checkpointTime(DateTime? lastSuccessfulEventAt) => lastSuccessfulEventAt ?? DateTime.UtcNow;

  /// <summary>The checkpoint a live apply's row write records: its last applied event.</summary>
  private static RowCheckpoint _checkpointOf(ApplyState state) =>
      new(
          state.LastSuccessfulEventId!.Value,
          _checkpointType(state.LastSuccessfulEventType),
          state.CheckpointCommitSequence,
          _checkpointTime(state.LastSuccessfulEventAt),
          state.LifeId,
          state.RecordedEventsSinceSnapshot);

  /// <summary>
  /// The checkpoint a row write records: the last applied event's id, type, commit sequence and time, the record's life,
  /// and the events applied since the stream's newest snapshot (#3360).
  /// </summary>
  internal readonly record struct RowCheckpoint(
      Guid EventId, string EventType, long? CommitSequence, DateTime EventAt, Guid? LifeId = null,
      int? EventsSinceSnapshot = null) {
    /// <summary>
    /// The metadata a row written at this checkpoint records, whether the write lands now or a write-behind batch holds it
    /// (#2247): the last applied event's identity and commit sequence, and the record's life. The runner reads it back on
    /// the next run (ReadForApplyAsync, or GetMetadataByStreamIdAsync) to filter out already-applied events (idempotency
    /// across worker crashes between row upsert and cursor advance). CommitSequence is the load-bearing field for that
    /// filter: UUIDv7 event ids can invert under concurrent emission, so an event-id-only comparison silently drops a
    /// late-delivered event with a smaller id but a larger commit sequence; when both sides carry one, the filter prefers it.
    /// </summary>
    public global::Whizbang.Core.Lenses.PerspectiveMetadata ToMetadata() {
      var (checkpointEventId, checkpointEventType, checkpointCommitSequence, checkpointEventAt, checkpointLifeId, checkpointEventsSinceSnapshot) = this;
      return new() {
        EventId = checkpointEventId.ToString("D"),
        EventType = checkpointEventType,
        Timestamp = checkpointEventAt,
        CommitSequence = checkpointCommitSequence,
        LifeId = checkpointLifeId?.ToString("D"),
        EventsSinceSnapshot = checkpointEventsSinceSnapshot,
      };
    }
  }

  /// <summary>The life a replay starts with (#3028): the stored record's when it starts from a snapshot, else none yet.</summary>
  private static Guid? _replayStartLifeId(bool fromSnapshot, global::Whizbang.Core.Perspectives.PerspectiveApplyRead applyRead) =>
      fromSnapshot
        ? _lifeIdOf(applyRead.Metadata, deletedId: null, applyRead.Version.State != global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Absent)
        : null;

  /// <summary>The life an overwrite-only rewind writes (#3028): the stored record's, or, for a record it creates, its event's.</summary>
  private async Task<Guid?> _overwriteLifeIdAsync(
      Guid streamId, global::Whizbang.Core.Perspectives.PerspectiveRowVersion rowVersion, MessageEnvelope<IEvent> last,
      CancellationToken cancellationToken) =>
      rowVersion.State != global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Absent
        ? _lifeIdOf(await _perspectiveStore.GetMetadataByStreamIdAsync(streamId, cancellationToken), deletedId: null)
        : last.MessageId.Value;

  /// <summary>
  /// The life of the record a fold starts from (#3028): the one its metadata records; for a record written before life
  /// ids were, the one the stamps written so far name it by (its deleted_id when deleted, the empty key when live); none
  /// for a stream with no record.
  /// </summary>
  private static Guid? _lifeIdOf(global::Whizbang.Core.Lenses.PerspectiveMetadata? metadata, Guid? deletedId, bool liveRecord = true) {
    if (Guid.TryParse(metadata?.LifeId, out var recorded)) {
      return recorded;
    }
    if (deletedId is { } deleted) {
      return deleted;
    }
    return liveRecord ? Guid.Empty : null;
  }

  /// <summary>
  /// The row a write lands on: whether it exists, the events folded into it (which date a row it inserts), the scope it
  /// is written with, and the row version the write is checked against (issue #928).
  /// </summary>
  internal readonly record struct RowWriteTarget(
      bool RowExists,
      IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> Folded,
      global::Whizbang.Core.Lenses.ScopeWrite Scope = default,
      global::Whizbang.Core.Perspectives.PerspectiveRowVersion ExpectedVersion = default);

  /// <summary>
  /// The scope this apply writes, decided by the model's [InheritScope] over the row the apply read.
  /// </summary>
  private global::Whizbang.Core.Lenses.ScopeWrite _resolveScopeWrite(
      PerspectiveScope? lastScope,
      global::Whizbang.Core.Perspectives.PerspectiveApplyRead applyRead,
      bool rowExists,
      PerspectiveScope? scopeEventScope)
    => global::Whizbang.Core.Lenses.ScopeInheritance.Resolve(
        lastScope, applyRead.Scope, rowExists, _traits.InheritScopeOnCreate, _traits.InheritScopeAlways, scopeEventScope);

  /// <summary>
  /// Saves the model atomically.
  /// This is the ONLY place where database writes occur (unit of work pattern).
  /// Checkpoint persistence happens through the return value of RunAsync - the
  /// PerspectiveWorker collects checkpoint completions and hands them to
  /// PerspectiveCompletionFlushWorker, which persists them via IWorkCoordinator.CompletePerspectiveAsync
  /// (the complete_perspective SQL function).
  /// </summary>
  /// <returns>
  /// Whether the row was written. False when the store's ordering guard refused the write, which leaves the row
  /// untouched and must not be reported as a changed row (#1342).
  /// </returns>
  /// <remarks>
  /// Internal so its write guard (#1677) is tested directly (#2469): every caller passes a model an Apply produced, so
  /// the guard's refusal cannot be reached through them, and it stays because a write of the scaffolded default would
  /// store a row no event made.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseSnapshotTests.cs:TheRowWrite_RefusesAModelNoApplyProduced_AndWritesNothingAsync</tests>
  internal async Task<bool> SaveModelAndCheckpointAsync(
      Guid streamId,
      string perspectiveName,
      TModel model,
      bool producedByApply,
      RowCheckpoint checkpoint,
      RowWriteTarget target,
      CancellationToken cancellationToken) {

    // The last check before the write (#1677): a row is stored only from a model an Apply produced, or the stored
    // row or snapshot an apply continues from, never from the scaffolded default built as Apply input.
    if (!global::Whizbang.Core.Perspectives.PerspectiveRowWriteGuard.AllowsWrite(producedByApply, _logger, perspectiveName, streamId)) {
      return false;
    }

    var (metadata, rowStartedAt) = await _rowWriteStartAsync(
        streamId, checkpoint, target.RowExists, target.Folded, cancellationToken);
    using var rowStart = global::Whizbang.Core.Perspectives.PerspectiveRowStart.Begin(streamId, rowStartedAt);
    var scope = target.Scope.Scope;
    var forceUpdateScope = target.Scope.ForceUpdate;
    var expectedVersion = target.ExpectedVersion;

    // Upsert model (insert or update): metadata.EventId records the last applied event so the next run can skip
    // already-applied events (see RunWithEventsAsync idempotency guard), and expectedVersion lands the write only on the
    // row version the apply read (issue #928). The result says whether the row was written: the store's ordering guard
    // can refuse it quietly (#1342).
    var physicalFieldValues = PhysicalFieldValues(model);
    if (physicalFieldValues is not null) {
      // A model with physical fields writes their values to their columns; a Split model's document omits them.
      model = StripPhysicalFields(model);
      return await _perspectiveStore.TryUpsertWithPhysicalFieldsAsync(
          streamId,
          model,
          physicalFieldValues,
          scope,
          forceUpdateScope,
          metadata,
          expectedVersion,
          cancellationToken
      );
    }
    if (scope != null) {
      return await _perspectiveStore.TryUpsertAsync(
          streamId,
          model,
          scope,
          forceUpdateScope,
          metadata,
          expectedVersion,
          cancellationToken
      );
    }
    return await _perspectiveStore.TryUpsertAsync(
        streamId,
        model,
        new global::Whizbang.Core.Lenses.PerspectiveScope(),
        false,
        metadata,
        expectedVersion,
        cancellationToken
    );
  }

  /// <summary>
  /// What every write of a folded row is stamped with, whichever statement writes it (#2246): the metadata of the last
  /// applied event, and the time the row started, which an inserted row is dated at.
  /// </summary>
  private async Task<(global::Whizbang.Core.Lenses.PerspectiveMetadata Metadata, DateTime? RowStartedAt)> _rowWriteStartAsync(
      Guid streamId,
      RowCheckpoint checkpoint,
      bool rowExists,
      IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> folded,
      CancellationToken cancellationToken) {
    var metadata = checkpoint.ToMetadata();

    // A row this write may insert is dated at the first event folded into it (#2154), not at the write's own time, which
    // is the last folded event's and goes to updated_at; or at its stream's recorded start once the stream no longer holds
    // its first event (#2152, the superseding reaper or a prefix truncate removed it). The event store is asked only when
    // the row is not known to exist and the fold does not begin with the stream's first event; an update never moves
    // created_at.
    // <docs>fundamentals/events/superseding-events#what-a-rebuild-keeps</docs>
    var rowStartedAt = await global::Whizbang.Core.Perspectives.PerspectiveRowStart.ResolveAsync(
        _eventStore, streamId, rowExists, folded, cancellationToken);
    return (metadata, rowStartedAt);
  }

  /// <summary>
  /// Prepares the write <see cref="SaveModelAndCheckpointAsync"/> makes, for a set-based write (#2246): the same
  /// physical values and Split stripping, handed to the store's preparation. Called inside the row start
  /// <see cref="_rowWriteStartAsync"/> resolved, as the upsert is.
  /// </summary>
  private global::Whizbang.Core.Perspectives.PendingPerspectiveWrite? _prepareRowWrite(
      Guid streamId,
      TModel model,
      global::Whizbang.Core.Lenses.PerspectiveMetadata metadata,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      global::Whizbang.Core.Perspectives.PerspectiveRowVersion expectedVersion) {
    // Prepare the row write the upsert would make, with the same document, physical values and scope; the batch's write
    // sink writes it with the rest of the batch.
    var physicalFieldValues = PhysicalFieldValues(model);
    if (physicalFieldValues is not null) {
      model = StripPhysicalFields(model);
      return _perspectiveStore.PrepareWrite(
          streamId,
          model,
          scope ?? new global::Whizbang.Core.Lenses.PerspectiveScope(),
          forceUpdateScope,
          metadata,
          expectedVersion,
          physicalFieldValues
      );
    }
    // The upsert without physical fields writes a null scope as an empty one that forces no update.
    return _perspectiveStore.PrepareWrite(
        streamId,
        model,
        scope ?? new global::Whizbang.Core.Lenses.PerspectiveScope(),
        scope != null && forceUpdateScope,
        metadata,
        expectedVersion,
        null
    );
  }

  /// <summary>What an evicted ephemeral row can be rebuilt from (issues #1483, #1506).</summary>
  private enum EvictedRowFloor {
    /// <summary>No snapshot of the stream is placed before the incoming batch.</summary>
    None,
    /// <summary>A snapshot is placed before the batch and the current serialization version reads it.</summary>
    Readable,
    /// <summary>A snapshot is placed before the batch but was written in a serialization version that cannot be read.</summary>
    Stale,
  }

  /// <summary>
  /// The snapshot floor an ephemeral perspective's evicted row can be rebuilt from: the snapshot placed before
  /// <paramref name="beforeEventId"/> in stream order (issue #1483), and whether it can be read (issue #1506). It is
  /// the same lookup and the same read the rewind core makes, so <see cref="EvictedRowFloor.Readable"/> here means
  /// the rewind will restore from it. A stale floor is reported apart from a missing one so the warning names it.
  /// </summary>
  private async Task<(EvictedRowFloor State, Guid SnapshotEventId)> _evictedRowFloorAsync(
      Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken cancellationToken) {
    if (_snapshotStore is null) {
      return (EvictedRowFloor.None, Guid.Empty);
    }
    var floor = await _snapshotStore.GetLatestSnapshotBeforeEventInStreamOrderAsync(
        streamId, perspectiveName, beforeEventId, cancellationToken);
    if (!floor.HasValue) {
      return (EvictedRowFloor.None, Guid.Empty);
    }
    var state = await _fromSnapshotJsonAsync(floor.Value.SnapshotData, cancellationToken) is null ? EvictedRowFloor.Stale : EvictedRowFloor.Readable;
    return (state, floor.Value.SnapshotEventId);
  }

  /// <inheritdoc/>
  /// <remarks>
  /// The replay starts at the stream's start, so every decision it makes again is at or after where it starts, and folds
  /// in memory exactly as a rewind does, with the collective replay applier deciding again the applies it is asked to. It
  /// writes nothing: no row, no stamp, no snapshot, no cursor; it takes no apply lock and publishes no rewind event. A row
  /// whose history cannot be replayed (an ephemeral perspective's reaped bodies, a deleted archive) returns null.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
  public async Task<global::Whizbang.Core.Perspectives.CollectiveRowRedecision?> DecideCollectivesAgainAsync(
      Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(perspectiveName);
    if (!_modelHasCollectives()) {
      return global::Whizbang.Core.Perspectives.CollectiveRowRedecision.Unchanged;
    }
    if (_traits.IsEphemeral || await _deletedArchiveExtentAsync(streamId, cancellationToken) is not null) {
      return null;
    }
    var stored = await _perspectiveStore.GetByStreamIdAsync(streamId, cancellationToken);
    var startedPurged = await _isPurgedAsync(streamId, perspectiveName, cancellationToken);
    // Nothing is written, so no row version is needed, and a replay from the stream's start reads nothing else of the row.
    var run = _newReplayRun(new ReplayRunStart(
        streamId, perspectiveName, CreateEmptyModel(streamId), FromASnapshot: false, default,
        global::Whizbang.Core.Perspectives.PerspectiveApplyRead.Unchecked, startedPurged,
        _serviceProvider.GetRequiredService<TPerspective>(), SnapshotsOn: false, FoldsCollectives: true, CollectiveStartSequence: null));
    await _foldReplayPassesAsync(run, cancellationToken);
    var outcome = run.Outcome;
    var decisions = outcome.Redecisions is { } redecided ? _decisionSetOf(outcome, redecided).Decisions : [];
    return new global::Whizbang.Core.Perspectives.CollectiveRowRedecision(decisions, !_sameModel(stored, outcome));
  }

  /// <summary>Whether the stored row is the one a replay ended with: both absent, or the same document.</summary>
  private static bool _sameModel(TModel? stored, ReplayOutcome outcome) {
    var replayed = outcome.PendingPurge || !outcome.ProducedByApply ? null : outcome.UpdatedModel;
    if (stored is null || replayed is null) {
      return stored is null && replayed is null;
    }
    using var storedDocument = JsonSerializer.SerializeToDocument(stored, _snapshotTypeInfo);
    using var replayedDocument = JsonSerializer.SerializeToDocument(replayed, _snapshotTypeInfo);
    return storedDocument.RootElement.GetRawText() == replayedDocument.RootElement.GetRawText();
  }

  /// <inheritdoc/>
  public Task<PerspectiveCursorCompletion> RewindAndRunAsync(
      Guid streamId,
      string perspectiveName,
      Guid triggeringEventId,
      CancellationToken cancellationToken = default)
    => RewindAndRunAsync(streamId, perspectiveName, triggeringEventId, triggeringCommitSequence: null, cancellationToken);

  /// <inheritdoc/>
  public async Task<PerspectiveCursorCompletion> RewindAndRunAsync(
      Guid streamId,
      string perspectiveName,
      Guid triggeringEventId,
      long? triggeringCommitSequence,
      CancellationToken cancellationToken = default) {

    // Same-pod Apply serialization (rewind-vs-live race fix). Acquired BEFORE
    // the snapshot read so the in-memory replay window cannot interleave with
    // a live drain Apply on the same (streamId, perspectiveName).
    await using IAsyncDisposable? __applyLock = _applyCoordinator is null
        ? null
        : await _applyCoordinator.AcquireAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false);

    return await _rewindAndRunCoreAsync(
        streamId, perspectiveName, triggeringEventId, triggeringCommitSequence, cancellationToken);
  }

  /// <summary>
  /// The rewind body, ASSUMING the apply lock is already held. Two callers: the public
  /// RewindAndRunAsync (acquires the lock above) and RunAsync's resurrection-on-wake branch
  /// (which runs under the lock RunAsync itself acquired - re-acquiring here would deadlock).
  /// </summary>
  private async Task<PerspectiveCursorCompletion> _rewindAndRunCoreAsync(
      Guid streamId,
      string perspectiveName,
      Guid triggeringEventId,
      long? triggeringCommitSequence,
      CancellationToken cancellationToken = default) {

    var startedAt = DateTimeOffset.UtcNow;
    if (_traits.KeepsTipSnapshot && _snapshotStore is not null) {
      // #2463: a tip at or above the late event was taken without it, so a later rewind restoring it would lose it.
      await _snapshotStore.DeleteTipSnapshotFromAsync(streamId, perspectiveName, triggeringEventId, cancellationToken);
    }
    var floor = await _rewindFloorAsync(streamId, perspectiveName, triggeringEventId, triggeringCommitSequence, cancellationToken);
    var hasSnapshot = floor.HasSnapshot;
    // #1738: the snapshot's version when an archive covers the snapshot, so the replay reads the archived events after it.
    var readThroughArchiveAfterVersion = floor.From.ReadThroughArchiveAfterVersion;

    // Fire PerspectiveRewindStarted system event as System user
    // These events are marked [AuditEvent(Exclude = true)] to skip the audit pipeline
    // which requires security context that doesn't exist during background rewind.
    //
    // One id per rewind, minted here and shared by the Started/Completed pair, the way a rebuild
    // mints one per run. It is the stream these two events are written to. Passing the rewound
    // stream here instead wrote them into the application stream itself, where they took a version
    // and a commit sequence and turned up in every later replay, audit, stream read and version
    // count of that aggregate (#1360). The stream that was rewound travels as a plain property.
    // Time-ordered so a reader can sort rewinds without joining anything.
    Guid rewindStreamId = global::Whizbang.Core.ValueObjects.TrackedGuid.New();
    var dispatcher = _serviceProvider.GetService<IDispatcher>();
    if (dispatcher is not null) {
      await _publishRewindStartedAsync(dispatcher, new PerspectiveRewindStarted(
          rewindStreamId, streamId, perspectiveName, triggeringEventId, floor.From.EventId, hasSnapshot, startedAt));
    }

    // In-memory replay: apply all events without intermediate DB writes
    // Lenses see pre-replay data until the single atomic write at the end
    PerspectiveCursorCompletion result;
    if (_traits.IsEphemeral && !hasSnapshot) {
      // Ephemeral out-of-grace straggler. No snapshot floor survives before this late event, and
      // this stream's consumed bodies have been reaped (wh_event_body rows deleted, pointer-only).
      // _runFromModelAsync(null model, null anchor) would replay from event zero over reaped/absent
      // bodies and silently corrupt the authoritative model. The reorder window (grace + snapshot
      // floor) was exceeded, so the accepted loss is that this straggler does not rewind: keep the
      // current out-of-order-but-present model and do NOT move the cursor. LastEventId = Guid.Empty
      // is the "nothing replayed" completion: ReportPerspectiveCompletionAsync skips the checkpoint
      // write on it, so the cursor stays where it is (never rewound backward to the straggler).
      // DroppedStragglers names the straggler so the worker retires its work once; reporting only
      // "nothing replayed" left it pending, and every claim dropped it again, without end (#1862).
      // <docs>fundamentals/events/ephemeral-events</docs>
      _logger.LogWarning(
          "Skipping ephemeral rewind for {PerspectiveName} stream {StreamId}: late event {TriggeringEventId} has no readable snapshot floor and this stream's ephemeral bodies are reaped; a full replay would corrupt the authoritative model. Straggler dropped: out-of-order rewind window exceeded. Its work is retired and the cursor is not moved.",
          perspectiveName, streamId, triggeringEventId);
      result = _droppedStraggler(streamId, perspectiveName, triggeringEventId);
    } else if ((!hasSnapshot || readThroughArchiveAfterVersion is not null)
        && await _deletedArchiveExtentAsync(streamId, cancellationToken) is { } deletedExtent) {
      // #1964: the replay needs archived history (from the stream's start it reads the archived prefix through the gap;
      // from a snapshot an archive covers it reads the archived events after it), and that archive was deleted. A replay
      // would fold the hot events alone and write a partial row as the whole. A rewind always reads through the archive,
      // as a rebuild that opts in to archived data does, so it refuses as that rebuild skips the stream (#1958): the row
      // and the cursor are left as they are, and the late event is named dropped so the worker retires its work instead
      // of refusing it again on every claim. A rewind from a snapshot no archive covers never reads the archive and
      // never asks.
      // <docs>fundamentals/perspectives/rewind#deleted-archive</docs>
      _logger.LogWarning(
          "Refusing rewind of {PerspectiveName} stream {StreamId} for late event {TriggeringEventId}: the replay needs the stream's archived history and its archive was deleted ({ArchivedExtent}), so a replay would fold only the hot events. The row and the cursor are left as they are, and the late event is dropped.",
          perspectiveName, streamId, triggeringEventId, deletedExtent);
      result = _droppedStraggler(streamId, perspectiveName, triggeringEventId);
    } else {
      floor.AnnounceReplay();
      result = await _replayCheckedAsync(
          streamId, perspectiveName, floor.SnapshotModel, floor.SnapshotData, floor.From, cancellationToken);
    }

    // Fire PerspectiveRewindCompleted system event
    if (dispatcher is not null) {
      await _publishRewindCompletedAsync(dispatcher, new PerspectiveRewindCompleted(
          rewindStreamId, streamId, perspectiveName, triggeringEventId, result.LastEventId,
          result.EventsProcessed,
          startedAt, DateTimeOffset.UtcNow));
    }

    return result;
  }

  /// <summary>
  /// Where a rewind restores from: the snapshot's model and stored form with where the replay after it starts, or none
  /// for a full replay; and the lines that announce the replay. They are logged only on the branch that replays, once the
  /// rewind knows it replays: a rewind that needs archived history whose archive was deleted (#1964) refuses instead, and
  /// an ephemeral perspective with no floor drops its late event instead (#1862), and each of those logs its own line.
  /// </summary>
  private readonly record struct RewindFloor(
      TModel? SnapshotModel, JsonDocument? SnapshotData, ReplayFrom From, bool HasSnapshot, Action AnnounceReplay);

  /// <summary>
  /// The floor a rewind for a late event restores from (<see cref="RewindFloor"/>): the snapshot the store places before
  /// the trigger when the replay can read it and it holds only events that come first in the replay's order, else none.
  /// </summary>
  private async ValueTask<RewindFloor> _rewindFloorAsync(
      Guid streamId, string perspectiveName, Guid triggeringEventId, long? triggeringCommitSequence, CancellationToken cancellationToken) {
    if (_snapshotStore is null) {
      return new RewindFloor(null, null, default, HasSnapshot: false, () => _logger.LogWarning(
          "Snapshot store not available for {PerspectiveName} stream {StreamId}, performing full replay due to late event {TriggeringEventId}",
          perspectiveName, streamId, triggeringEventId));
    }
    var (snapshot, snapshotModel, announceReplay) =
        await _placeSnapshotAsync(streamId, perspectiveName, triggeringEventId, triggeringCommitSequence, cancellationToken);
    if (snapshot is null || snapshotModel is null) {
      return new RewindFloor(null, null, default, HasSnapshot: false, announceReplay);
    }
    return new RewindFloor(
        snapshotModel,
        snapshot.SnapshotData,
        new ReplayFrom(
            snapshot.SnapshotEventId,
            snapshot.ArchivedThroughVersion is null ? null : snapshot.SnapshotVersion,
            snapshot.CollectivesThroughSequence) {
          StampMark = snapshot.StampMark,
        },
        HasSnapshot: true,
        announceReplay);
  }

  /// <summary>
  /// The snapshot the store places before a late event, read, with the lines that announce the replay from it: none
  /// for one an archive covers that records no version, or for a readable one that does not hold only events that come
  /// first in the replay's order; one with no model for one that cannot be read; and none when the store places none.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The snapshot has to sit before the triggering event IN THE ORDER THE REPLAY FOLDS, because the rewind
  /// restores it and replays forward from there. A snapshot is taken at the event with the highest version it
  /// holds and holds every event up to that version, so the store selects the newest one below the trigger's
  /// version (commit sequence and event id run backward against the stream for retroactively stamped rows and
  /// can name a snapshot later than the trigger, #1355). Version order is the replay's order only for a stream
  /// with no origin to deal, though: a single-origin stream replays in origin order, which can put an event
  /// above the snapshot's version before one it holds. Restoring such a snapshot folds the earlier event after
  /// the later one, so the floor is judged by the replay's own order (ReplayFloor, #2379): everything the
  /// snapshot holds must come first in that order, and the trigger after it.
  /// </para>
  /// <para>
  /// There is no fallback to any other order. The one fallback is from a refused tip snapshot to the floor
  /// (#2463): a tip is a speed copy, and the floor below it is judged by the same ReplayFloor rule. Past the
  /// floor there is none, because a fallback there is not a safety net, it is the same wrong answer arriving
  /// one branch later: it fires exactly when the floor cannot be placed. A full replay costs more and
  /// reproduces the row; a wrong restore point leaves a read model nothing is pending to repair.
  /// </para>
  /// </remarks>
  private async ValueTask<(global::Whizbang.Core.Perspectives.PerspectiveSnapshotFloor? Snapshot, TModel? SnapshotModel, Action AnnounceReplay)> _placeSnapshotAsync(
      Guid streamId, string perspectiveName, Guid triggeringEventId, long? triggeringCommitSequence, CancellationToken cancellationToken) {
    var snapshot = await _snapshotStore!.GetSnapshotFloorAsync(
        streamId, perspectiveName, triggeringEventId, cancellationToken);
    var placed = await _placeCandidateAsync(streamId, perspectiveName, triggeringEventId, triggeringCommitSequence, snapshot, cancellationToken);
    if (snapshot is { IsTip: true } && placed.SnapshotModel is null) {
      // #2463: a tip the rewind cannot restore gives way to the floor below it, which is judged by the same rules; the
      // floor, not a dropped late event or a replay over reaped bodies, is what a tip was only ever a shortcut past.
      var floor = await _snapshotStore.GetFloorSnapshotAsync(streamId, perspectiveName, triggeringEventId, cancellationToken);
      placed = await _placeCandidateAsync(streamId, perspectiveName, triggeringEventId, triggeringCommitSequence, floor, cancellationToken);
    }
    return placed;
  }

  /// <summary>
  /// Reads the candidate <see cref="_placeSnapshotAsync"/> was given and judges it (#2379), with the lines that announce
  /// the replay from it.
  /// </summary>
  private async ValueTask<(global::Whizbang.Core.Perspectives.PerspectiveSnapshotFloor? Snapshot, TModel? SnapshotModel, Action AnnounceReplay)> _placeCandidateAsync(
      Guid streamId, string perspectiveName, Guid triggeringEventId, long? triggeringCommitSequence,
      global::Whizbang.Core.Perspectives.PerspectiveSnapshotFloor? snapshot, CancellationToken cancellationToken) {
    // #1738: a snapshot an archive covers, but that records no version, cannot say where the archive's events after it
    // begin, so it is not used: the replay starts from the stream's start, which reads through the archive by its gap.
    if (snapshot?.ArchivedThroughVersion is not null && snapshot.SnapshotVersion is null) {
      var coveredSnapshotEventId = snapshot.SnapshotEventId;
      return (null, null, () => _logCoveredSnapshotNotUsed(
          perspectiveName, streamId, coveredSnapshotEventId, triggeringEventId, triggeringCommitSequence));
    }
    if (snapshot is null) {
      return (null, null, () => _logNoSnapshotPlaced(perspectiveName, streamId, triggeringEventId, triggeringCommitSequence));
    }

    var snapshotModel = await _fromSnapshotJsonAsync(snapshot.SnapshotData, cancellationToken);
    if (snapshotModel is null) {
      return (snapshot, null, () => _logger.LogWarning(
          "Snapshot for {PerspectiveName} stream {StreamId} has a stale serialization version; performing full replay due to late event {TriggeringEventId}",
          perspectiveName, streamId, triggeringEventId));
    }
    // #2379: a readable snapshot is a floor only when the events it holds come first in the replay's order. A snapshot
    // an archive covers, of a stream whose archive was deleted, is refused by the rewind core without reading anything
    // (#1964).
    if ((snapshot.ArchivedThroughVersion is null || await _deletedArchiveExtentAsync(streamId, cancellationToken) is null)
        && !global::Whizbang.Core.Perspectives.ReplayFloor.Qualifies(
          await _streamAsReplayedAsync(streamId, cancellationToken), snapshot.SnapshotVersion, triggeringEventId,
          await _streamOrderRuleAsync(cancellationToken))) {
      var refusedSnapshotEventId = snapshot.SnapshotEventId;
      var refusedSnapshotVersion = snapshot.SnapshotVersion;
      // The refusal is the one line this replay logs.
      return (null, null, () => _logger.LogWarning(
          "Snapshot of {PerspectiveName} stream {StreamId} at {SnapshotEventId} (stream version {SnapshotVersion}) does not hold only events that come before late event {TriggeringEventId} in replay order; performing full replay",
          perspectiveName, streamId, refusedSnapshotEventId, refusedSnapshotVersion, triggeringEventId));
    }
    return (snapshot, snapshotModel, () => _logger.LogWarning(
        "Restoring {PerspectiveName} stream {StreamId} from snapshot at {SnapshotEventId} (stream version {SnapshotVersion}) due to late event {TriggeringEventId} (detected at commit sequence {TriggeringCommitSequence})",
        perspectiveName, streamId, snapshot.SnapshotEventId, snapshot.SnapshotVersion, triggeringEventId, triggeringCommitSequence));
  }

  /// <summary>
  /// The lines a full replay logs when the snapshot placed before its late event is covered by an archive and records no
  /// stream version, so it is not used, and no other snapshot is placed.
  /// </summary>
  private void _logCoveredSnapshotNotUsed(
      string perspectiveName, Guid streamId, Guid coveredSnapshotEventId, Guid triggeringEventId, long? triggeringCommitSequence) {
    _logger.LogWarning(
        "Snapshot of {PerspectiveName} stream {StreamId} at {SnapshotEventId} is covered by an archive and records no stream version; performing full replay through the archive due to late event {TriggeringEventId}",
        perspectiveName, streamId, coveredSnapshotEventId, triggeringEventId);
    _logNoSnapshotPlaced(perspectiveName, streamId, triggeringEventId, triggeringCommitSequence);
  }

  /// <summary>The line a full replay logs when no snapshot is placed before its late event.</summary>
  private void _logNoSnapshotPlaced(string perspectiveName, Guid streamId, Guid triggeringEventId, long? triggeringCommitSequence) =>
      _logger.LogWarning(
          "No snapshot of {PerspectiveName} stream {StreamId} is placed before event {TriggeringEventId} (detected at commit sequence {TriggeringCommitSequence}); performing full replay",
          perspectiveName, streamId, triggeringEventId, triggeringCommitSequence);

  /// <summary>Publishes the start of a rewind; a failure to publish is logged and does not stop the rewind.</summary>
  private async Task _publishRewindStartedAsync(IDispatcher dispatcher, PerspectiveRewindStarted started) {
    try {
      await dispatcher.AsSystem().ForAllTenants().PublishAsync(started);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _logger.LogDebug(ex, "Failed to publish PerspectiveRewindStarted for {PerspectiveName} stream {StreamId}",
        started.PerspectiveName, started.RewoundStreamId);
    }
  }

  /// <summary>Publishes the end of a rewind; a failure to publish is logged and does not fail the rewind.</summary>
  private async Task _publishRewindCompletedAsync(IDispatcher dispatcher, PerspectiveRewindCompleted completed) {
    try {
      await dispatcher.AsSystem().ForAllTenants().PublishAsync(completed);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _logger.LogDebug(ex, "Failed to publish PerspectiveRewindCompleted for {PerspectiveName} stream {StreamId}",
        completed.PerspectiveName, completed.RewoundStreamId);
    }
  }

  /// <summary>
  /// Every event of the stream this perspective folds, as a full replay reads it, so
  /// <see cref="global::Whizbang.Core.Perspectives.ReplayFloor"/> can place the snapshot in the replay's order (#2379). A
  /// body reaped from an ephemeral stream is not read (consumed, snapshot-covered history), and an archived prefix is
  /// read only where the store reads through the archive; events missing from the read are below the snapshot and held
  /// by it, so the check places the snapshot among the events it can see.
  /// </summary>
  private async Task<IReadOnlyList<MessageEnvelope<IEvent>>> _streamAsReplayedAsync(
      Guid streamId, CancellationToken cancellationToken) {
    var stream = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in _eventStore.ReadPolymorphicAsync(streamId, null, _handledEventTypes, cancellationToken)) {
      stream.Add(envelope);
    }
    return stream;
  }

  /// <summary>
  /// The completion of a rewind that replayed nothing and dropped its late event: the cursor is not moved (an empty last
  /// event skips the checkpoint write), nothing was written, and the late event is named so the worker retires its work.
  /// </summary>
  private static PerspectiveCursorCompletion _droppedStraggler(Guid streamId, string perspectiveName, Guid triggeringEventId) =>
      new() {
        StreamId = streamId,
        PerspectiveName = perspectiveName,
        PerspectiveType = typeof(TPerspective),
        LastEventId = Guid.Empty,
        Status = PerspectiveProcessingStatus.None,
        EventsProcessed = 0,
        RowChanged = false,  // the rewind was skipped, so nothing was written
        DroppedStragglers = [triggeringEventId],
      };

  /// <summary>
  /// How much of the stream's archive was deleted (#1964), from the stream lifecycle ledger: the extent when the stream
  /// lost archived history, or null when it did not, or when the host registers no ledger (it has no archive).
  /// </summary>
  private async Task<global::Whizbang.Core.Archival.ArchivedStreamExtent?> _deletedArchiveExtentAsync(
      Guid streamId, CancellationToken cancellationToken) {
    var ledger = _serviceProvider.GetService<global::Whizbang.Core.Archival.IArchivedStreamExtents>();
    if (ledger is null) {
      return null;
    }
    var extents = await ledger.GetExtentsAsync([streamId], cancellationToken);
    return extents.TryGetValue(streamId, out var extent)
        && extent is global::Whizbang.Core.Archival.ArchivedStreamExtent.PrefixDeleted
          or global::Whizbang.Core.Archival.ArchivedStreamExtent.WholeDeleted
      ? extent
      : null;
  }

  /// <summary>
  /// The rewind's replay, retried when its write is refused because the row moved (#1863). The replay writes against the
  /// row version it read before it read any event, as a live apply writes against the version it read (#928). A writer
  /// that folds a newer event into the row while the rewind replays moves that version, and the store refuses the
  /// rewind's write with <see cref="global::Whizbang.Core.Perspectives.PerspectiveRowConflictException"/>: the replay runs
  /// again from the same restore point, now reading the newer event too, so the row ends with the rewind's correction
  /// and the newer event. Bounded like the live apply's retry; a row that moves under every replay fails the rewind,
  /// which the worker counts and retries.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRewindWriteCheckTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLateEventApplyTests.cs:ARowThatMovesWhileARewindReplays_EndsWithTheCorrectionAndTheNewerEventAsync</tests>
  private async Task<PerspectiveCursorCompletion> _replayCheckedAsync(
      Guid streamId,
      string perspectiveName,
      TModel? snapshotModel,
      JsonDocument? snapshotData,
      ReplayFrom from,
      CancellationToken cancellationToken) {
    var attempt = 0;
    while (true) {
      attempt++;
      // A replay that is refused restarts from the same snapshot, read again from its stored form so nothing the
      // refused replay folded carries into the next one.
      var initialModel = attempt == 1 || snapshotData is null ? snapshotModel : await _fromSnapshotJsonAsync(snapshotData, cancellationToken);
      try {
        return await _runFromModelAsync(streamId, perspectiveName, initialModel, from, cancellationToken);
      } catch (global::Whizbang.Core.Perspectives.PerspectiveRowConflictException conflict)
          when (_retriesReplayConflict(conflict, perspectiveName, streamId, attempt)) {
        // Replay again onto the moved row.
      }
    }
  }

  /// <summary>
  /// Whether a rewind's replay whose write was refused because the row moved runs again (#1863): true, logged at Debug,
  /// until the last attempt; then false, logged at Warning, and the conflict fails the rewind.
  /// </summary>
  private bool _retriesReplayConflict(
      global::Whizbang.Core.Perspectives.PerspectiveRowConflictException conflict, string perspectiveName, Guid streamId, int attempt) {
    if (attempt < MAX_ROW_CONFLICT_ATTEMPTS) {
      _logger.LogDebug(
          conflict,
          "Row for {PerspectiveName} stream {StreamId} changed while a rewind replayed it (replay {Attempt} of {MaxAttempts}); replaying again onto the moved row",
          perspectiveName,
          streamId,
          attempt,
          MAX_ROW_CONFLICT_ATTEMPTS
      );
      return true;
    }
    _logger.LogWarning(
        conflict,
        "Row for {PerspectiveName} stream {StreamId} changed under each of {MaxAttempts} rewind replays; the rewind fails and is retried. Nothing stale was written",
        perspectiveName,
        streamId,
        MAX_ROW_CONFLICT_ATTEMPTS
    );
    return false;
  }

  /// <summary>
  /// Replays events in-memory starting from a provided model (or empty model if null).
  /// Does NOT call GetByStreamIdAsync - uses the provided model directly.
  /// No intermediate DB writes - single atomic UpsertAsync at the end.
  /// No lifecycle hooks - receptors are suppressed via ProcessingMode on the PerspectiveWorker context.
  /// </summary>
  // FUTURE: optimize _runFromModelAsync to use RunWithEventsAsync with pre-supplied events
  private async Task<PerspectiveCursorCompletion> _runFromModelAsync(
      Guid streamId,
      string perspectiveName,
      TModel? initialModel,
      ReplayFrom from,
      CancellationToken cancellationToken) {
    var replayFromEventId = from.EventId;

    // Use provided model or create empty one (full replay from event zero)
    // The row version this replay writes against, read before any event is (#1863): a writer that commits after this
    // read moves the version and the write below is refused, and one that committed before it stored its event first,
    // so the replay reads that event. A store that tracks no versions returns Unchecked and writes as it always did.
    var applyRead = await _perspectiveStore.ReadForApplyAsync(streamId, cancellationToken);
    var rowVersion = applyRead.Version;

    var currentModel = initialModel ?? CreateEmptyModel(streamId);

    // Purge stays purged (issue #1027): a full replay begins purged when the stream is marked, exactly as the
    // live drain does on a missing row - the history before an operator purge is gone, so the fold alone could
    // not reproduce it. A replay from a snapshot starts from a live row and folds any purge it meets.
    var startedPurged = initialModel is null && await _isPurgedAsync(streamId, perspectiveName, cancellationToken);

    // Get perspective instance from DI
    var perspective = _serviceProvider.GetRequiredService<TPerspective>();

    // Slice 24c: intermediate-snapshot tracking. When the rewind interval is configured
    // (> 0) we snapshot every N events DURING the replay, not just at the end. Subsequent
    // rewinds - including "very late" events whose MessageId falls between intermediate
    // points and the end - find a qualifying snapshot rather than replaying from event zero.
    var snapshotsOn = _snapshotStore is not null && _snapshotOptions?.Value.Enabled == true;

    // An overwrite-only perspective (#1869): every Apply builds the row from its event alone, so the last event decides
    // the row and the rewind applies only it. It answers null when the last event cannot decide alone (a purge-capable
    // event in the stream, an Apply that returns no model or throws), and the full fold below runs instead. A stream
    // that starts purged is folded in full, because only the fold knows when an Apply resurrects it.
    // <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
    // A model with collectives is folded in full (#1956): a collective committed after the last event changes the row the
    // last event alone would write.
    var foldsCollectives = _modelHasCollectives();
    if (_traits.IsOverwriteOnly && !startedPurged && !foldsCollectives
        && await _replayLastEventOnlyAsync(streamId, perspectiveName, perspective, rowVersion, replayFromEventId, _handledEventTypes, cancellationToken)
          is { } lastEventOnly) {
      return lastEventOnly;
    }

    // #1956: a rewind is a replay, so it folds the row's collectives as a rebuild does. It folds those committed after
    // where it starts: after the snapshot's event, whose model already holds the ones committed before it, or every one
    // for a replay from the stream's start. Each folds once across the catch-up passes, and none moves the checkpoint.
    long? collectiveStartSequence = foldsCollectives && replayFromEventId is Guid snapshotEventId
        ? await _eventStore.GetCommitSequenceAsync(snapshotEventId, cancellationToken)
        : null;
    // #1963: how far the row holds its collectives at its last stream event, for the snapshots this replay takes. It holds
    // what the start held (the snapshot's mark, or the snapshot-event rule for a snapshot that records none) and every
    // collective folded before that event, whose own commit sequence it reaches too. A collective folded with no commit
    // sequence cannot be described by one, so the replay's snapshots then record no mark.
    var run = _newReplayRun(new ReplayRunStart(
        streamId, perspectiveName, currentModel, initialModel is not null, from, applyRead, startedPurged, perspective, snapshotsOn,
        foldsCollectives, collectiveStartSequence));

    await _foldReplayPassesAsync(run, cancellationToken);

    var outcome = run.Outcome;
    outcome.CollectivesHeldThrough = run.HeldThrough.Mark;
    outcome.StampsHeldThrough = run.HeldThrough.StampMark;
    outcome.CollectivesSettled = run.HeldThrough.Settled;
    return await _finishReplayAsync(outcome, cancellationToken);
  }

  /// <summary>Where a replay starts and what it is decided with before its first event (<see cref="_newReplayRun"/>).</summary>
  private readonly record struct ReplayRunStart(
      Guid StreamId, string PerspectiveName, TModel Model, bool FromASnapshot, ReplayFrom From,
      global::Whizbang.Core.Perspectives.PerspectiveApplyRead ApplyRead, bool StartedPurged, TPerspective Perspective, bool SnapshotsOn,
      bool FoldsCollectives, long? CollectiveStartSequence);

  /// <summary>A replay about to fold its first event: the model it starts from and the state its passes share.</summary>
  private ReplayRun _newReplayRun(ReplayRunStart start) {
    var heldStart = start.From.CollectivesThroughSequence ?? start.CollectiveStartSequence;
    var run = new ReplayRun {
      Outcome = new ReplayOutcome {
        StreamId = start.StreamId,
        PerspectiveName = start.PerspectiveName,
        RowVersion = start.ApplyRead.Version,
        ReplayFromEventId = start.From.EventId,
        LastSuccessfulEventId = start.From.EventId,
        UpdatedModel = start.Model,
        // True once the model is one an Apply produced: a snapshot's model was, the scaffolded empty one is only Apply
        // input. A replay whose every event the perspective declines writes nothing, exactly as the live drain does,
        // instead of storing the scaffold as a blank row (#1677).
        ProducedByApply = start.FromASnapshot,
        PendingPurge = start.StartedPurged,
        StartedPurged = start.StartedPurged,
        Replayed = _traits.KeepsLives ? [] : null,
        // #3028: a replay from a snapshot continues the stored record's life; one from the stream's start finds it.
        LifeId = _replayStartLifeId(start.FromASnapshot, start.ApplyRead),
      },
      Perspective = start.Perspective,
      From = start.From,
      ApplyRead = start.ApplyRead,
      FromASnapshotModel = start.FromASnapshot,
      SnapshotsOn = start.SnapshotsOn,
      RewindSnapshotInterval = start.SnapshotsOn ? _snapshotOptions!.Value.RewindSnapshotIntervalEvents : 0,
      FoldsCollectives = start.FoldsCollectives,
      FanOutKeys = _modelHasFanOuts() ? new FanOutKeys() : null,
      CollectiveStartSequence = start.CollectiveStartSequence,
      HeldThrough = new CollectiveHold(start.FoldsCollectives, heldStart, startDescribed: start.From.EventId is null || heldStart is not null) {
        StampMark = start.From.StampMark,
      },
    };

    return run;
  }

  /// <summary>
  /// Folds every catch-up pass of a replay into it, from where it starts until the store has nothing more after it.
  /// </summary>
  private async Task _foldReplayPassesAsync(ReplayRun run, CancellationToken cancellationToken) {
    // v0.688 - Rewind catch-up loop (a production forensic fix). The original
    // implementation read events ONCE here and applied that fixed list. Events
    // appended to the stream during the in-memory apply window were silently
    // dropped (a production bulk-import saga landed with a handful of per-item
    // entries missing even though all events were durable). The wrapping while
    // loop re-checks the event store after each
    // apply pass - if new events arrived they get picked up in the next
    // iteration instead of being lost between PerspectiveRewindStarted and
    // PerspectiveRewindCompleted. The loop exits when the read returns zero
    // new events (event store quiescent w.r.t. lastSuccessfulEventId).
    // Bounded by MAX_REWIND_CATCH_UP_ITERATIONS as a safety against pathological
    // append rates; in practice 1-2 iterations cover the bulk-import case.
    // <docs>fundamentals/perspectives/rewind#catch-up-loop</docs>
    // <tests>tests/Whizbang.Core.Component.Tests/Perspectives/PerspectiveRewindCompletionGapTests.cs</tests>
    // <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ReconcileRewindScenarioTests.cs</tests>
    // <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReconcileRewindDeclarationSqlTests.cs</tests>
    var rewindCatchUpIterations = 0;
    var anchorEventId = run.Outcome.ReplayFromEventId;
    while (true) {
      rewindCatchUpIterations++;
      if (rewindCatchUpIterations > MAX_REWIND_CATCH_UP_ITERATIONS) {
        _logger.LogWarning(
            "Rewind for {PerspectiveName} stream {StreamId} hit MAX_REWIND_CATCH_UP_ITERATIONS ({Max}); breaking - sustained append rate exceeds apply rate, projection may still trail event-store HEAD until next claim cycle",
            run.Outcome.PerspectiveName, run.Outcome.StreamId, MAX_REWIND_CATCH_UP_ITERATIONS);
        break;
      }

      var events = await _readReplayPassAsync(run, anchorEventId, firstPass: rewindCatchUpIterations == 1, cancellationToken);
      if (events.Count == 0) {
        // Event store quiescent: the rewind has caught up to HEAD AT THIS COMMIT.
        // This is the contract PerspectiveRewindCompleted now honors.
        break;
      }

      // Apply all events in memory - no intermediate DB writes, no lifecycle hooks
      await _foldReplayPassAsync(run, events, cancellationToken);

      // v0.688 - advance the catch-up anchor past everything this pass READ so the next
      // iteration's ReadPolymorphicAsync only returns events appended since. The store reads after the anchor's
      // position in the stream, its version (#2379), so the anchor is the event read last in stream order, never the
      // largest id, which sits anywhere in a stream whose ids and versions disagree.
      // Collectives are other streams' events, so they never anchor this stream's read; a pass that folded only
      // collectives leaves the anchor where it was.
      anchorEventId = global::Whizbang.Core.Perspectives.StreamReadAnchor.After(
        events.Where(e => e.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent), anchorEventId);
    }
  }

  /// <summary>
  /// One full replay in progress (<see cref="_runFromModelAsync"/>): what it folds into (<see cref="Outcome"/>) and what
  /// its catch-up passes share. One per replay, so the per-event fold passes it by reference and allocates nothing.
  /// </summary>
  private sealed class ReplayRun {
    /// <summary>What the replay folded, for the write that ends it.</summary>
    public required ReplayOutcome Outcome { get; init; }

    /// <summary>The perspective whose Apply folds the events.</summary>
    public required TPerspective Perspective { get; init; }

    /// <summary>Where the replay starts.</summary>
    public required ReplayFrom From { get; init; }

    /// <summary>The row as the replay read it before any event, which a first pass's collectives take their tenant from.</summary>
    public required global::Whizbang.Core.Perspectives.PerspectiveApplyRead ApplyRead { get; init; }

    /// <summary>True when the replay restores a snapshot's model rather than starting from the stream's start.</summary>
    public bool FromASnapshotModel { get; init; }

    /// <summary>Whether snapshots are on, decided once for the replay.</summary>
    public bool SnapshotsOn { get; init; }

    /// <summary>Every how many applied events the replay takes an intermediate snapshot (slice 24c); 0 for none.</summary>
    public int RewindSnapshotInterval { get; init; }

    /// <summary>Events applied since the last intermediate snapshot.</summary>
    public int EventsSinceIntermediateSnapshot { get; set; }

    /// <summary>Whether the replay folds the model's collectives (#1956).</summary>
    public bool FoldsCollectives { get; init; }

    /// <summary>The commit sequence of the snapshot's event, after which the replay's collectives were committed.</summary>
    public long? CollectiveStartSequence { get; init; }

    /// <summary>The collectives folded so far, so each folds once across the catch-up passes.</summary>
    public HashSet<Guid> FoldedCollectives { get; } = [];

    /// <summary>The streams the row's fan-out keys took (#2621), or null for a model no fan-out targets.</summary>
    public FanOutKeys? FanOutKeys { get; init; }

    /// <summary>Whether a fan-out a merge brought in is new to the replay: each folds once across the catch-up passes.</summary>
    public bool AdmitFanOut(MessageEnvelope<IEvent> fanOut) => FoldedCollectives.Add(fanOut.MessageId.Value);

    /// <summary>
    /// #2379: an intermediate snapshot is taken only where the fold so far is every event up to some version, at that
    /// version's event: a fold in origin order can hold a later version before an earlier one.
    /// </summary>
    public global::Whizbang.Core.Perspectives.FoldedVersionPrefix FoldedPrefix { get; } = new();

    /// <summary>How far the row holds its collectives at its last stream event (#1963).</summary>
    public required CollectiveHold HeldThrough { get; init; }
  }

  /// <summary>
  /// Reads one catch-up pass of a replay from the anchor, in the order it folds, with the row's collectives merged
  /// among the stream's events.
  /// </summary>
  private async Task<List<MessageEnvelope<IEvent>>> _readReplayPassAsync(
      ReplayRun run, Guid? anchorEventId, bool firstPass, CancellationToken cancellationToken) {
    var outcome = run.Outcome;
    var streamId = outcome.StreamId;
    var eventTypes = _handledEventTypes;
    // Read events from the current anchor. First pass uses replayFromEventId
    // (snapshot or null=from-beginning). Subsequent passes use the last event
    // we applied, so we only pick up the delta of events appended since.
    var events = new global::System.Collections.Generic.List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>();
    // #1738: the first pass from a snapshot an archive covers reads the archived events after it, then the hot ones; every
    // later pass resumes after the last event applied, which is hot.
    var read = firstPass && run.From.ReadThroughArchiveAfterVersion is long afterVersion
        ? _eventStore.ReadPolymorphicThroughArchiveAsync(streamId, anchorEventId, afterVersion, eventTypes, cancellationToken)
        : _eventStore.ReadPolymorphicAsync(streamId, anchorEventId, eventTypes, cancellationToken);
    await foreach (var envelope in read.WithCancellation(cancellationToken)) {
      events.Add(envelope);
    }
    // #2152: the first of the stream's own events the replay reads, across every pass.
    outcome.FirstStreamEvent ??= events.Count > 0 ? events[0] : null;

    // Ordering invariant: origin order for a single-origin stream, else commit order when every event is
    // stamped, else id order. The inversion detector is commit-sequence-authoritative, and an id-ordered replay
    // would silently undo newer writes. The rule lives in ReplayEventOrder, which the rebuild shares.
    if (events.Count > 1) {
      events = [.. global::Whizbang.Core.Perspectives.ReplayEventOrder.Order(events, await _streamOrderRuleAsync(cancellationToken))];
    }

    // The row's collectives committed after the replay's start, merged among the stream's events in commit order (#1956).
    // A first pass from a snapshot with no stream event after it still folds those committed since the snapshot, for the
    // tenant the row is stored under.
    if (run.FoldsCollectives
        && _collectiveTenant(events, run.ApplyRead, firstPassFromASnapshot: firstPass && run.FromASnapshotModel)
          is { Known: true } tenant) {
      var replayStart = new global::Whizbang.Core.Perspectives.CollectiveReplayStart(tenant.TenantId, run.From.EventId, run.CollectiveStartSequence) {
        CollectivesThroughSequence = run.From.CollectivesThroughSequence,
        RowId = run.Outcome.StreamId,
        StampMark = run.From.StampMark,
        // #3028 I3: the cursor of this perspective says where the row's history changed.
        PerspectiveName = run.Outcome.PerspectiveName,
      };
      var merged = await _collectiveReplayApplier!.InterleaveAfterAsync(typeof(TModel), events, replayStart, cancellationToken);
      var foldedCollectives = run.FoldedCollectives;
      events = [.. merged.Where(e => e.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent || foldedCollectives.Add(e.MessageId.Value))];
      // #2621: the fan-outs of each stream the row's keys hold where this pass starts. A key the row held when the replay
      // started brings those committed after the replay's start, as a collective; one a pass's event set, those committed
      // after that event. A later pass reads them again for what was committed since, and each folds once.
      if (run.FanOutKeys is { } fanOutKeys) {
        foreach (var key in _fanOutKeysOf(run.Outcome.UpdatedModel)) {
          _ = fanOutKeys.Take(key, replayStart);
          await _mergeFanOutsAsync(events, 0, key, fanOutKeys.StartOf(key), run.AdmitFanOut, cancellationToken);
        }
      }
    }

    run.FoldedPrefix.Read(events.Where(e => e.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent));
    return events;
  }

  /// <summary>
  /// Folds one catch-up pass of a replay into it, event by event, taking each intermediate snapshot that falls due.
  /// </summary>
  private async Task _foldReplayPassAsync(ReplayRun run, List<MessageEnvelope<IEvent>> events, CancellationToken cancellationToken) {
    for (var i = _skipReplayToUnconditionalPurge(run, events); i < events.Count; i++) {
      var envelope = events[i];
      // #2918: the model this event folds onto, which a collective's snapshot may serialize, has its keys cached.
      await _keysOfAsync(run.Outcome.UpdatedModel, cancellationToken);
      var snapshotDue = _foldReplayEvent(run, envelope);
      // ... and so has the model it folds to, which an intermediate snapshot serializes.
      await _keysOfAsync(run.Outcome.UpdatedModel, cancellationToken);
      if (snapshotDue is { } snapshotAt) {
        await _takeIntermediateSnapshotAsync(run, snapshotAt, cancellationToken);
      }
      // #2621: a key the event gave the row brings its stream's fan-outs committed after the event into the rest of the pass.
      if (run.FanOutKeys is { } keys && envelope.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent) {
        await _mergeTakenFanOutsAsync(events, i + 1, run.Outcome.UpdatedModel, keys, _takenAt(envelope), run.AdmitFanOut, cancellationToken);
      }
    }
  }

  /// <summary>
  /// A pass whose last event always purges the row (#1151) discards whatever the events before it fold: they move the
  /// frontier and count as processed, and only the purge is applied. Returns the index the fold starts from.
  /// </summary>
  private int _skipReplayToUnconditionalPurge(ReplayRun run, List<MessageEnvelope<IEvent>> events) {
    if (events.Count <= 1 || !IsUnconditionalPurge(events[^1].Payload)) {
      return 0;
    }
    var outcome = run.Outcome;
    var foldFrom = events.Count - 1;
    foreach (var skipped in events.Take(foldFrom)) {
      if (skipped.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent) {
        _advanceReplayPosition(outcome, skipped);
        _ = run.FoldedPrefix.Folded(skipped);
      }
      outcome.EventsProcessed++;
    }
    return foldFrom;
  }

  /// <summary>
  /// Moves a replay's frontier and its last-in-stream position past an event it read, and counts the event toward the
  /// stream's next snapshot (#3360).
  /// </summary>
  private static void _advanceReplayPosition(ReplayOutcome outcome, MessageEnvelope<IEvent> envelope) {
    (outcome.FrontierEventId, outcome.FrontierCommitSequence) = _advanceFrontier(outcome.FrontierEventId, outcome.FrontierCommitSequence, envelope);
    outcome.LastInStream.Offer(envelope);
    outcome.EventsSinceSnapshot++;
  }

  /// <summary>
  /// Folds one replayed event into the replay: a collective, a skip or resurrection, or an Apply. Returns the event an
  /// intermediate snapshot is due at, or null. Synchronous, over the replay's one state object, so it allocates nothing
  /// of its own per event.
  /// </summary>
  private MessageEnvelope<IEvent>? _foldReplayEvent(ReplayRun run, MessageEnvelope<IEvent> envelope) {
    var outcome = run.Outcome;
    var @event = envelope.Payload;

    // A collective folds into the row and moves no checkpoint and no frontier (#1956), as in a rebuild (#1931). A purged
    // row has nothing to fold into. Its scope is the collective's, not the row's, so it is not tracked for the write.
    if (@event is global::Whizbang.Core.Messaging.ICollectiveEvent) {
      _foldReplayCollective(run, envelope);
      return null;
    }
    // A stream event after collectives: the row at the last event is the one this event leaves.
    outcome.ModelAtLastEvent?.Dispose();
    outcome.ModelAtLastEvent = null;
    run.HeldThrough.ReachEvent(envelope.LocalCommitSequence);

    // Track scope from envelope for perspective upsert
    var envelopeScope = envelope.GetCurrentScope();
    if (envelopeScope?.Scope != null) {
      outcome.LastScope = envelopeScope.Scope;
    }

    // A purged stream stays purged: skip the event unless its Apply returns Resurrect. The frontier still
    // moves past a skipped event, so the cursor never re-flags it as a straggler.
    outcome.Replayed?.Add(envelope);
    if (outcome.PendingPurge) {
      _foldReplayOntoPurged(run, envelope);
      return null;
    }
    // #3063: a deleted stream skips an event unless its Apply undeletes or starts a new life, as the live fold does.
    if (outcome.Lives is { IsDeleted: true } deletedLives) {
      _foldReplayOntoDeleted(run, deletedLives, envelope);
      return null;
    }

    // Apply event to model using perspective's pure Apply method
    if (!_tryApplyReplay(run, envelope, out var appliedModel, out var action)) {
      return null;
    }
    _takeReplayAction(outcome, envelope, appliedModel, action);
    if (action == global::Whizbang.Core.Perspectives.ModelAction.Undelete) {
      outcome.UndeleteConflicts++;
    }

    outcome.LastSuccessfulEventId = envelope.MessageId.Value;
    outcome.LastSuccessfulEventAt = _eventTime(envelope);
    outcome.LastSuccessfulEventType = PerspectiveRunnerTypeNames.Recorded(@event.GetType());
    outcome.EventsProcessed++;
    _advanceReplayPosition(outcome, envelope);
    var prefixAt = run.FoldedPrefix.Folded(envelope);
    return _intermediateSnapshotDue(run) ? prefixAt : null;
  }

  /// <summary>Folds a collective into a replay's row, unless the row is purged; it counts as processed either way.</summary>
  private void _foldReplayCollective(ReplayRun run, MessageEnvelope<IEvent> envelope) {
    var outcome = run.Outcome;
    if (envelope.Payload is global::Whizbang.Core.Perspectives.RedecidedCollectiveEvent redecided) {
      // #3028 I3: the decision is written with the row, under a stamp order no snapshot of this replay can know yet, so
      // none is taken; the next live fold takes one, with the mark the database holds then.
      (outcome.Redecisions ??= []).Add(redecided);
      run.HeldThrough.MeetInFlight();
      redecided.LifeId = outcome.LifeId;
      // #3028 H43: at a cut where the record is deleted, an apply that defers or skips deleted records does not reach it;
      // under Defer it is pending at the record's undelete.
      if (outcome.Lives is { IsDeleted: true }
          && redecided.SoftDeletedRows is global::Whizbang.Core.Perspectives.SoftDeletedRowTreatment.Defer
            or global::Whizbang.Core.Perspectives.SoftDeletedRowTreatment.Skip) {
        redecided.Reached = false;
        redecided.Deferred = redecided.SoftDeletedRows == global::Whizbang.Core.Perspectives.SoftDeletedRowTreatment.Defer;
        outcome.EventsProcessed++;
        return;
      }
    }
    var updatedModel = outcome.UpdatedModel;
    if (!outcome.PendingPurge && updatedModel is not null) {
      // The row at its last event, taken when collectives committed after that event fold into it: the snapshot this
      // replay ends with is taken at that event, so it must not hold them, or a rewind from it would fold them again.
      var snapshotsOn = run.SnapshotsOn;
      var modelAtLastEvent = outcome.ModelAtLastEvent;
      if (snapshotsOn && modelAtLastEvent is null) {
        modelAtLastEvent = _toSnapshotJson(updatedModel);
      }
      outcome.ModelAtLastEvent = modelAtLastEvent;
      outcome.UpdatedModel = (TModel?)_collectiveReplayApplier!.ApplyInMemory(
          typeof(TModel), updatedModel, outcome.StreamId, envelope.Payload);
      outcome.ProducedByApply = true;
      if (envelope.Payload is global::Whizbang.Core.Perspectives.StampedCollectiveEvent stamped) {
        run.HeldThrough.FoldStamp(stamped.Seq);
      } else {
        run.HeldThrough.Fold(envelope.LocalCommitSequence);
      }
      // #1970: a collective still in flight may yet reach the row live, so no snapshot of this replay says what it holds.
      if (_collectiveReplayApplier.IsInFlight(envelope.Payload)) {
        run.HeldThrough.MeetInFlight();
      }
    }
    outcome.EventsProcessed++;
  }

  /// <summary>
  /// An event of a replay whose stream is soft-deleted (#3063): skipped and counted, unless its Apply undeletes the
  /// record or starts a new life, exactly as the live fold decides (<see cref="_foldOntoDeleted"/>). The checkpoint and
  /// the frontier move past it either way.
  /// </summary>
  private void _foldReplayOntoDeleted(
      ReplayRun run, global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel> lives, MessageEnvelope<IEvent> envelope) {
    var outcome = run.Outcome;
    var deletedModel = lives.DeletedModel!;
    var (applied, action) = _tryApplyOnDeleted(run.Perspective, outcome.StreamId, deletedModel, envelope);
    outcome.LastSuccessfulEventId = envelope.MessageId.Value;
    outcome.LastSuccessfulEventAt = _eventTime(envelope);
    outcome.EventsProcessed++;
    _advanceReplayPosition(outcome, envelope);
    _ = run.FoldedPrefix.Folded(envelope);
    switch (action) {
      case global::Whizbang.Core.Perspectives.ModelAction.Undelete:
        lives.Undelete(envelope);
        outcome.LifeId = lives.CurrentLifeId;
        outcome.UpdatedModel = applied ?? deletedModel;
        break;
      case global::Whizbang.Core.Perspectives.ModelAction.Resurrect:
        outcome.LifeId = envelope.MessageId.Value;
        lives.NewLife(outcome.Replayed!.Count - 1, outcome.LifeId);
        outcome.UpdatedModel = applied ?? CreateEmptyModel(outcome.StreamId);
        break;
      default:
        outcome.DeletedEventsSkipped++;
        return;
    }
    outcome.ProducedByApply = true;
    outcome.LastSuccessfulEventType = PerspectiveRunnerTypeNames.Recorded(envelope.Payload.GetType());
  }

  /// <summary>
  /// An event of a replay whose stream is purged (issue #1027): skipped, unless its Apply returns Resurrect, which
  /// recreates the row. The checkpoint and the frontier move past it either way.
  /// </summary>
  private void _foldReplayOntoPurged(ReplayRun run, MessageEnvelope<IEvent> envelope) {
    var outcome = run.Outcome;
    var @event = envelope.Payload;
    var resurrection = _tryResurrect(run.Perspective, outcome.StreamId, @event, envelope.IsFirstInLocalStream);
    outcome.LastSuccessfulEventId = envelope.MessageId.Value;
    outcome.LastSuccessfulEventAt = _eventTime(envelope);
    outcome.EventsProcessed++;
    _advanceReplayPosition(outcome, envelope);
    _ = run.FoldedPrefix.Folded(envelope);
    if (resurrection is null) {
      outcome.PurgedEventsSkipped++;
      return;
    }
    outcome.PendingPurge = false;
    outcome.Resurrected = true;
    outcome.LifeId = envelope.MessageId.Value;
    outcome.UpdatedModel = resurrection;
    outcome.ProducedByApply = true;
    outcome.LastSuccessfulEventType = PerspectiveRunnerTypeNames.Recorded(@event.GetType());
  }

  /// <summary>
  /// Runs a replayed event's Apply. An Apply that throws is logged and skipped: the checkpoint moves past it, and false
  /// is returned.
  /// </summary>
  private bool _tryApplyReplay(
      ReplayRun run,
      MessageEnvelope<IEvent> envelope,
      out TModel? appliedModel,
      out global::Whizbang.Core.Perspectives.ModelAction action) {
    var outcome = run.Outcome;
    var perspective = run.Perspective;
    try {
      (appliedModel, action) = _applyEvent(perspective, outcome.UpdatedModel, envelope.Payload, envelope.IsFirstInLocalStream);
      return true;
    } catch (Exception applyEx) {
      _logger.LogError(
          applyEx,
          "Error applying {EventType} to perspective stream {StreamId}, skipping event {EventId}",
          global::Whizbang.Core.TypeNameFormatter.SimpleName(envelope.Payload.GetType()),
          outcome.StreamId,
          envelope.MessageId.Value
      );
      outcome.LastSuccessfulEventId = envelope.MessageId.Value;
      outcome.LastSuccessfulEventAt = _eventTime(envelope);
      outcome.EventsProcessed++;
      _ = run.FoldedPrefix.Folded(envelope);
      appliedModel = null;
      action = default;
      return false;
    }
  }

  /// <summary>What a replay does with the model and the action an Apply returned.</summary>
  private static void _takeReplayAction(
      ReplayOutcome outcome,
      MessageEnvelope<IEvent> envelope,
      TModel? appliedModel,
      global::Whizbang.Core.Perspectives.ModelAction action) {
    switch (action) {
      case global::Whizbang.Core.Perspectives.ModelAction.Delete:
        // #3063: as the live fold does (_takeApplyAction): the live record moves aside, keyed by this event.
        if (appliedModel is null && !outcome.ProducedByApply) {
          break;
        }
        outcome.UpdatedModel = appliedModel ?? outcome.UpdatedModel;
        outcome.ProducedByApply = true;
        var replayedLife = outcome.LifeId ??= envelope.MessageId.Value;
        (outcome.Lives ??= global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel>.Live(
            outcome.RowVersion.State != global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Absent))
          .Delete(envelope, new DateTimeOffset(_eventTime(envelope), TimeSpan.Zero), outcome.UpdatedModel!, outcome.Replayed ?? [envelope],
            replayedLife);
        break;
      case global::Whizbang.Core.Perspectives.ModelAction.Purge:
        outcome.PurgedInReplay = true;
        outcome.Lives = null;
        outcome.LifeId = null;
        outcome.PendingPurge = true;
        outcome.PurgeEventId = envelope.MessageId.Value;
        outcome.UpdatedModel = null;
        break;
      default:
        if (appliedModel != null) {
          outcome.UpdatedModel = appliedModel;
          outcome.ProducedByApply = true;
          outcome.LifeId ??= envelope.MessageId.Value;
        }
        break;
    }
  }

  /// <summary>
  /// Slice 24c: counts an applied event toward the replay's next intermediate snapshot, and says whether one is due.
  /// Counted only while the replay holds a row an Apply produced and no folded collective is in flight.
  /// </summary>
  private static bool _intermediateSnapshotDue(ReplayRun run) {
    var outcome = run.Outcome;
    if (run.RewindSnapshotInterval <= 0
        || outcome.PendingPurge || outcome.UpdatedModel is null || !outcome.ProducedByApply || !run.HeldThrough.Settled
        || outcome.Lives is { IsDeleted: true }) {
      return false;
    }
    run.EventsSinceIntermediateSnapshot++;
    return run.EventsSinceIntermediateSnapshot >= run.RewindSnapshotInterval;
  }

  /// <summary>
  /// Slice 24c: takes an intermediate snapshot at <paramref name="prefixAt"/>, the point where the fold is a version
  /// prefix (#2379). Puts a snapshot at THIS point in the stream's history so future rewinds for late events with
  /// MessageId near this point find a qualifying restore point. PruneOldSnapshotsAsync caps total snapshots per stream
  /// so this can't bloat the table without bound.
  /// </summary>
  private async Task _takeIntermediateSnapshotAsync(
      ReplayRun run, MessageEnvelope<IEvent> prefixAt, CancellationToken cancellationToken) {
    var outcome = run.Outcome;
    var streamId = outcome.StreamId;
    var perspectiveName = outcome.PerspectiveName;
    if (await _cadenceSnapshotSlotTakenAsync(streamId, perspectiveName, cancellationToken)) {
      return;
    }
    try {
      // Slice 26.11: resolve commit_sequence for the intermediate snapshot too,
      // so a rewind triggered by a "very late" event with commit_sequence between
      // intermediate snapshots finds the right restore point.
      var intermediateCommitSequence = await _eventStore.GetCommitSequenceAsync(
          prefixAt.MessageId.Value, cancellationToken);
      await _writeCadenceSnapshotAsync(
          streamId, perspectiveName,
          new CadenceSnapshot(prefixAt.MessageId.Value, intermediateCommitSequence, _toSnapshotJson(outcome.UpdatedModel!), run.HeldThrough.Mark,
            run.HeldThrough.StampMark),
          _snapshotOptions!.Value.MaxSnapshotsPerStream, cancellationToken);
      run.EventsSinceIntermediateSnapshot = 0;
      outcome.EventsSinceSnapshot = 0;
    } catch (Exception snapshotEx) when (snapshotEx is not OperationCanceledException) {
      // Intermediate snapshots are best-effort - failures here don't break the rewind.
      // The end-of-rewind snapshot is the durable fallback. Just log.
      _logger.LogDebug(snapshotEx,
          "Intermediate snapshot at event {EventId} for {PerspectiveName} stream {StreamId} failed; continuing replay",
          outcome.LastSuccessfulEventId!.Value, perspectiveName, streamId);
    }
  }

  /// <summary>
  /// The single write that ends a replay (#1869): the row, or its purge, at the replay's frontier, then the snapshot
  /// that follows every rewind that applied something. Both replays end here, the full fold and an overwrite-only
  /// perspective's last-event apply, so the two write a row the same way.
  /// </summary>
  private async Task<PerspectiveCursorCompletion> _finishReplayAsync(ReplayOutcome outcome, CancellationToken cancellationToken) {
    // #2918: every replay's model, an overwrite-only stream's last apply included, has its keys cached before it is saved.
    await _keysOfAsync(outcome.UpdatedModel, cancellationToken);
    var streamId = outcome.StreamId;
    var perspectiveName = outcome.PerspectiveName;
    var eventsProcessed = outcome.EventsProcessed;
    var frontierCommitSequence = outcome.FrontierCommitSequence;
    var rowChanged = false;  // True once this replay actually wrote or purged the row
    // Why a rebuild that folded events left the row untouched (#2252)
    var unchangedReason = global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported;

    // Single atomic write at the end - lenses see pre-replay data until this point.
    // Checkpoint at the replay's last event by stream version (#3153; the id frontier only where the store gives no
    // versions) and the max local sequence applied: a position below the stored one would be refused by the upsert's
    // ordering guard, discarding the very correction the rewind computed.
    if (eventsProcessed > 0) {
      (rowChanged, unchangedReason, var writtenSnapshot) = await _writeReplayRowAsync(outcome, cancellationToken);
      _reportPurgedEventsSkipped(perspectiveName, streamId, outcome.PurgedEventsSkipped);
      _reportLives(perspectiveName, streamId, outcome.DeletedEventsSkipped, outcome.UndeleteConflicts);

      await _perspectiveStore.FlushAsync(cancellationToken);

      _logger.LogDebug(
          "Replay completed: {EventCount} events for {PerspectiveName} stream {StreamId}, checkpoint: {CheckpointEventId}",
          eventsProcessed, perspectiveName, streamId, outcome.LastSuccessfulEventId);

      var snapshotBeforeWrite = await _snapshotAfterReplayAsync(outcome, writtenSnapshot, cancellationToken);
      snapshotBeforeWrite?.Dispose(); // no snapshot taken
    }
    outcome.ModelAtLastEvent?.Dispose(); // not handed to the store

    var resultStatus = eventsProcessed > 0 ? PerspectiveProcessingStatus.Completed : PerspectiveProcessingStatus.None;

    return new PerspectiveCursorCompletion {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      PerspectiveType = typeof(TPerspective),
      // #2366: the cursor reports one position, in the stream's one order: the replayed event last by version. It used
      // to report the largest id applied together with the largest commit sequence applied, a position no event has
      // when ids and versions disagree (copies stored after a newer event), and the cursor was put back on that id.
      // The id frontier stays the fallback when the store gives no versions.
      // A replay's last successful event starts at the event it replays from, so it already falls back to that event.
      LastEventId = outcome.LastInStream.Position ?? outcome.FrontierEventId ?? outcome.LastSuccessfulEventId ?? Guid.Empty,
      // Reported rather than left for the caller to rediscover. The caller used to look the id above
      // up among the rows its batch claimed, which a replay never applied, so the commit-sequence
      // cursor stayed behind while the event-id cursor moved and the inversion detector then
      // under-reported against the stale one (#1365).
      LastCommitSequence = frontierCommitSequence,
      // #2366: a replay from the stream's start read every event stamped at or below its frontier (a stamp is assigned
      // only after the event commits), so each is folded and the cursor stores the frontier. A replay from a snapshot
      // reads only the events after the snapshot's id, which says nothing about a stamp below the frontier.
      ReplayedThroughCommitSequence = eventsProcessed > 0 && outcome.ReplayFromEventId is null ? frontierCommitSequence : null,
      Status = resultStatus,
      RowChanged = rowChanged,
      UnchangedReason = unchangedReason,
      EventsProcessed = eventsProcessed
    };
  }

  /// <summary>
  /// The row write that ends a replay that applied events: the purge it ends in, the folded model, or nothing when no
  /// event produced a model (#2252). Returns whether the row changed, why a rebuild left it untouched, and the snapshot
  /// taken before the write (issue #983), which the caller hands to the snapshot or disposes.
  /// </summary>
  private async ValueTask<(bool RowChanged, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason Reason, JsonDocument? SnapshotBeforeWrite)> _writeReplayRowAsync(
      ReplayOutcome outcome, CancellationToken cancellationToken) {
    var streamId = outcome.StreamId;
    var perspectiveName = outcome.PerspectiveName;
    if (outcome.PendingPurge) {
      // The replay ends purged: record it first, then remove the row (a rewind can run over a live one).
      if (outcome.PurgeEventId.HasValue) {
        await _markPurgedAsync(streamId, perspectiveName, outcome.PurgeEventId, cancellationToken);
      }
      await _perspectiveStore.PurgeAsync(streamId, cancellationToken);
      return (true, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported, null);
    }
    // #3063: the deleted records this replay's events reproduce are removed before they are written again (a record a
    // changed history no longer deletes goes with them), and a purge the replay resurrected from removes them all.
    if (outcome.Replayed is { Count: > 0 } replayed) {
      await _perspectiveStore.RemoveDeletedLivesAsync(
          streamId, [.. replayed.Select(static e => e.MessageId.Value)], cancellationToken);
    }
    if (outcome.PurgedInReplay) {
      await _perspectiveStore.RemoveDeletedLivesAsync(streamId, deletedIds: null, cancellationToken);
    }
    if (outcome.Lives is { Changed: true } lives) {
      return await _saveReplayLivesAsync(outcome, lives, cancellationToken);
    }
    if (outcome.UpdatedModel == null || !outcome.ProducedByApply) {
      // No event produced a model, so there was nothing to write (#2252).
      return (false, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.NoModel, null);
    }
    return await _saveReplayRowAsync(outcome, cancellationToken);
  }

  /// <summary>
  /// The decisions a replay made again (#3028 I3), as its row's write carries them. A decision the replay never folded (the
  /// row did not exist at its cut) is "not reached".
  /// </summary>
  private static global::Whizbang.Core.Perspectives.CollectiveRowDecisionSet _decisionSetOf(
      ReplayOutcome outcome, List<global::Whizbang.Core.Perspectives.RedecidedCollectiveEvent> redecided) =>
    new(global::Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(TModel)), outcome.PerspectiveName, outcome.ReplayFromEventId,
      redecided.ConvertAll(static r => new global::Whizbang.Core.Perspectives.CollectiveRowDecision(
        r.ApplyId, r.Reached == true, r.WasReached, r.AnchorEventId, r.AnchorCommitSequence))) {
      // #3028 A.7: the catch-ups the decisions advance, each through its last apply decided here.
      CatchUps = [.. redecided.Where(static r => r.AbsenceId is not null).GroupBy(static r => r.AbsenceId!.Value)
        .Select(static g => new global::Whizbang.Core.Perspectives.CollectiveCatchUp(
          g.Key, g.Max(static r => r.ApplyId), g.Any(static r => r.ClosesAbsence)))],
    };

  /// <summary>
  /// The write of a replay that moved records between lives (#3063): each record on its own life, the one that held the
  /// live key first. A record the replay deleted is written with the model it was deleted with, at its deleting event;
  /// the live record, when the replay ends live, as any replay writes its row (<see cref="_saveReplayRowAsync"/>).
  /// </summary>
  private async ValueTask<(bool RowChanged, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason Reason, JsonDocument? SnapshotBeforeWrite)> _saveReplayLivesAsync(
      ReplayOutcome outcome, global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel> lives, CancellationToken cancellationToken) {
    var streamId = outcome.StreamId;
    (bool RowChanged, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason Reason, JsonDocument? SnapshotBeforeWrite) result =
      (true, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported, null);
    var readVersion = outcome.RowVersion;
    var writes = lives.Writes(outcome.Replayed ?? []);
    var archived = await _archivedAmongAsync(streamId, writes, cancellationToken);
    // #3028 H43: a decision is written with the record whose life it was made on; one made on a record this replay leaves
    // deleted goes with that record's write, the rest with the live record's.
    // A record a replay deletes always carries its life (the delete takes the current one), so a life names one write.
    var allDecisions = outcome.Redecisions ?? [];
    var deletedLives = writes.Where(static w => !w.IsLive).Select(static w => w.LifeId).ToHashSet();
    var liveDecisions = allDecisions.FindAll(r => !deletedLives.Contains(r.LifeId));
    outcome.Redecisions = liveDecisions.Count > 0 ? liveDecisions : null;
    foreach (var (write, removeAfter) in _aroundArchivedLives(writes, archived)) {
      using var life = write.Life.FromKey != write.Life.ToKey
          ? global::Whizbang.Core.Perspectives.PerspectiveRowLife.Begin(streamId, write.Life)
          : null;
      var version = write.Life.FromKey is null ? global::Whizbang.Core.Perspectives.PerspectiveRowVersion.Absent : readVersion;
      if (write.IsLive) {
        outcome.RowVersion = version;
        result = await _saveReplayRowAsync(outcome, cancellationToken);
        continue;
      }
      var (perspectiveName, updatedModel, producedByApply) = (outcome.PerspectiveName, write.Model!, true);
      var (modelLoadedFromDb, processedEvents) = (write.Life.FromKey is not null, write.Folded);
      var scope = global::Whizbang.Core.Lenses.ScopeInheritance.Resolve(
          outcome.LastScope, rowScope: null, rowExists: false, _traits.InheritScopeOnCreate, _traits.InheritScopeAlways, scopeEventScope: null).Scope;
      var made = allDecisions.FindAll(r => r.LifeId == write.LifeId);
      using var decisions = made.Count > 0
          ? global::Whizbang.Core.Perspectives.CollectiveRowDecisions.Begin(streamId, _decisionSetOf(outcome, made))
          : null;
      var tenant = scope?.TenantId;
      var deferred = made.FindAll(static r => r.Deferred).ConvertAll(static r => r.CollectiveEventId);
      var change = _absenceOf(tenant, perspectiveName, write, deferred);
      using var absence = change is null ? null : global::Whizbang.Core.Perspectives.CollectiveRowAbsences.Begin(streamId, change);
      await SaveModelAndCheckpointAsync(
          streamId, perspectiveName, updatedModel, producedByApply,
          _checkpointAt(write.Closing!, write.LifeId, _countAfterReplay(outcome, snapshotFollows: false)),
          new RowWriteTarget(
              modelLoadedFromDb,
              processedEvents,
              new global::Whizbang.Core.Lenses.ScopeWrite(scope, ForceUpdate: false),
              version),
          cancellationToken);
      await _removeLeftForArchiveAsync(streamId, write, removeAfter, cancellationToken);
    }
    return result;
  }

  /// <summary>
  /// Removes the record a write just moved to a life that is archived apart from the stream (#3063): the live record the
  /// history no longer leaves live, which is not kept here beside its archived copy.
  /// </summary>
  private async Task _removeLeftForArchiveAsync(
      Guid streamId, global::Whizbang.Core.Perspectives.PerspectiveLifeRecordWrite<TModel> write, bool removeAfter,
      CancellationToken cancellationToken) {
    if (removeAfter) {
      await _perspectiveStore.RemoveDeletedLivesAsync(streamId, [write.Life.ToKey], cancellationToken);
    }
  }

  /// <summary>
  /// The deleted records among a replay's writes that were archived apart from the stream (#3063), asked once, and only of
  /// a replay that writes a deleted record.
  /// </summary>
  private async ValueTask<IReadOnlySet<Guid>> _archivedAmongAsync(
      Guid streamId, IReadOnlyList<global::Whizbang.Core.Perspectives.PerspectiveLifeRecordWrite<TModel>> writes,
      CancellationToken cancellationToken) {
    Guid[] deleted = [.. writes.Where(static w => !w.IsLive).Select(static w => w.Life.ToKey)];
    return deleted.Length == 0
        ? new HashSet<Guid>()
        : await _perspectiveStore.ArchivedLivesAmongAsync(streamId, deleted, cancellationToken);
  }

  /// <summary>
  /// A replay's writes around the lives archived apart from the stream (#3063): a record the replay reproduces is left in
  /// the archive and never written back. A record it would insert is not written. When the live record the replay read
  /// would move to an archived life, the new life the replay ends with takes the live record over in place, rather than
  /// leaving it for a record that is not kept here; with no new life, the record is moved and then removed
  /// (<c>RemoveAfter</c>).
  /// </summary>
  private static List<(global::Whizbang.Core.Perspectives.PerspectiveLifeRecordWrite<TModel> Write, bool RemoveAfter)> _aroundArchivedLives(
      IReadOnlyList<global::Whizbang.Core.Perspectives.PerspectiveLifeRecordWrite<TModel>> writes, IReadOnlySet<Guid> archived) {
    var planned = new List<(global::Whizbang.Core.Perspectives.PerspectiveLifeRecordWrite<TModel>, bool)>(writes.Count);
    var newLife = writes.Any(static w => w.IsLive && w.Life.FromKey is null);
    var handedOver = false;
    foreach (var write in writes) {
      if (write.IsLive || !archived.Contains(write.Life.ToKey)) {
        planned.Add((handedOver && write.IsLive
            ? write with { Life = write.Life with { FromKey = global::Whizbang.Core.Perspectives.PerspectiveLives.LiveKey } }
            : write, false));
      } else if (write.Life.FromKey is not null) {
        handedOver = newLife;
        if (!newLife) {
          planned.Add((write, true));
        }
      }
    }
    return planned;
  }

  /// <summary>
  /// Writes a replay's folded model at the replay's frontier, against the row version it read before any event (#1863).
  /// </summary>
  private async ValueTask<(bool RowChanged, global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason Reason, JsonDocument? SnapshotBeforeWrite)> _saveReplayRowAsync(
      ReplayOutcome outcome, CancellationToken cancellationToken) {
    var streamId = outcome.StreamId;
    var perspectiveName = outcome.PerspectiveName;
    var rowVersion = outcome.RowVersion;
    var updatedModel = outcome.UpdatedModel!;
    var producedByApply = outcome.ProducedByApply;
    var lastSuccessfulEventId = outcome.LastSuccessfulEventId;
    var unchangedReason = global::Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported;
    var rebuilding = global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current
        is global::Whizbang.Core.Messaging.ProcessingMode.Rebuild;
    // #3153: the row is stamped at its last event in the stream's order, the replayed event with the highest version, which
    // is the position the store's versioned guard compares. Stamped at the highest id, a replay of a stream whose ids run
    // against its versions named a position below the row's own, and the write that carried the correction was refused.
    // The id frontier stays only for a store that gives no versions, where the id is the one order left; it is taken with
    // the floor's event (#2519), which the restored snapshot holds and whose id can sort above every one replayed after it.
    var checkpointEventId = outcome.LastInStream.Position
        ?? _idFrontierWithFloor(outcome.FrontierEventId ?? lastSuccessfulEventId!.Value, outcome.ReplayFromEventId);
    var replayCheckpointCommitSequence = outcome.FrontierCommitSequence
        ?? await _eventStore.GetCommitSequenceAsync(checkpointEventId, cancellationToken);
    // Issue #1002: the snapshot below follows every rewind that applied something, when snapshots are on.
    var snapshotDue = _snapshotStore is not null && _snapshotOptions?.Value.Enabled == true && lastSuccessfulEventId.HasValue
        && outcome.CollectivesSettled;
    // Issue #983: taken before the write, which strips a Split class model's promoted fields in place.
    // #1956: the row at its last event when collectives folded after it, so the snapshot holds none of them.
    var snapshotBeforeWrite = snapshotDue ? _takeModelAtLastEvent(outcome) ?? _snapshotBeforeWrite(updatedModel) : null;
    // #2252: a Split class model's fold, taken before the write strips its promoted fields; null for any other model.
    using var foldBeforeWrite = rebuilding ? _snapshotBeforeWrite(updatedModel) : null;
    // #3028 I3: a removal may have moved the row's history back below its recorded position; the replay's write lowers it
    // to the replay's frontier when the cursor's change point admits it, and keeps the ordering guard otherwise.
    using var historyChange = global::Whizbang.Core.Perspectives.PerspectiveRowHistoryChange.Begin(streamId, perspectiveName);
    // #3028 I3: the decisions this replay made again are written in the row's own statement.
    using var decisions = outcome.Redecisions is { } redecided
      ? global::Whizbang.Core.Perspectives.CollectiveRowDecisions.Begin(streamId, _decisionSetOf(outcome, redecided))
      : null;
    // #3028 H38: a replay that makes the record again (an evicted record woken) checks for its return.
    using var recreation = _recreationOf(
        perspectiveName, rowVersion.State == global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Absent) is { } change
      ? global::Whizbang.Core.Perspectives.CollectiveRowAbsences.Begin(streamId, change)
      : null;
    var rowChanged = await SaveModelAndCheckpointAsync(
        streamId, perspectiveName, updatedModel, producedByApply,
        new RowCheckpoint(
            checkpointEventId, _checkpointType(outcome.LastSuccessfulEventType), replayCheckpointCommitSequence,
            _checkpointTime(outcome.LastSuccessfulEventAt), outcome.LifeId, _countAfterReplay(outcome, snapshotDue)),
        new RowWriteTarget(
            rowVersion.State == global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Present,
            outcome.FirstStreamEvent is { } firstStreamEvent ? [firstStreamEvent] : [],
            // A rewind reads no stored scope, so it writes scope only if it recreates the row; an existing row keeps
            // its scope (Always fields catch up on the next live apply).
            new global::Whizbang.Core.Lenses.ScopeWrite(
                global::Whizbang.Core.Lenses.ScopeInheritance.Resolve(
                    outcome.LastScope, rowScope: null, rowExists: false, _traits.InheritScopeOnCreate, _traits.InheritScopeAlways, scopeEventScope: null).Scope,
                ForceUpdate: false),
            rowVersion),
        cancellationToken);
    if (rowChanged && outcome.Resurrected && outcome.StartedPurged) {
      await _clearPurgeAsync(streamId, perspectiveName, cancellationToken);
    }
    // The row did not move while the replay ran (a moved row is refused above, and replayed again), yet its
    // ordering guard refused the write: the row is stamped past everything this replay read. The replay's
    // correction is not in the row, and a rewind that wrote nothing is not one that applied (#1863).
    if (!rowChanged && rebuilding) {
      unchangedReason = _readRefusedRebuildWrite(
          foldBeforeWrite, updatedModel, await _perspectiveStore.GetByStreamIdAsync(streamId, cancellationToken));
    }
    if (!rowChanged) {
      _logger.LogWarning(
          "[diag.rewind.write.refused] {PerspectiveName} stream {StreamId}: the row is stamped past the rewind's frontier at event {EventId}, so the replay was not written and the row keeps what it holds",
          perspectiveName,
          streamId,
          checkpointEventId);
    }
    return (rowChanged, unchangedReason, snapshotBeforeWrite);
  }

  /// <summary>
  /// The count a replay's row write records (#3360): zero when a snapshot follows the write, else the events read after
  /// the newest snapshot the replay holds, the one it started from or an intermediate one it took; null when the
  /// perspective takes no snapshots.
  /// </summary>
  private int? _countAfterReplay(ReplayOutcome outcome, bool snapshotFollows) {
    if (snapshotFollows) {
      return 0;
    }
    return _takesSnapshots() ? outcome.EventsSinceSnapshot : null;
  }

  /// <summary>
  /// Creates the snapshot after a replay that wrote its row, when snapshots are on and the stream's slot is free.
  /// Returns the snapshot taken before the write when it was not handed to the store, for the caller to dispose.
  /// </summary>
  /// <remarks>
  /// Slice 26.11 / production forensic G3: resolve commit_sequence so the snapshot row carries it.
  /// Without this, GetLatestSnapshotBeforeCommitSequenceAsync (which filters
  /// snapshot_commit_sequence IS NOT NULL) silently misses this snapshot on subsequent
  /// rewinds - defeating the deterministic-replay invariant the column was added for.
  /// </remarks>
  private async ValueTask<JsonDocument?> _snapshotAfterReplayAsync(
      ReplayOutcome outcome, JsonDocument? snapshotBeforeWrite, CancellationToken cancellationToken) {
    var streamId = outcome.StreamId;
    var perspectiveName = outcome.PerspectiveName;
    var updatedModel = outcome.UpdatedModel;
    var lastSuccessfulEventId = outcome.LastSuccessfulEventId;
    if (_snapshotStore is not null && _snapshotOptions?.Value.Enabled == true
        && !outcome.PendingPurge && updatedModel is not null && outcome.ProducedByApply && lastSuccessfulEventId.HasValue
        && outcome.CollectivesSettled && outcome.Lives is not { IsDeleted: true }
        && !await _cadenceSnapshotSlotTakenAsync(streamId, perspectiveName, cancellationToken)) {
      // #2379: taken at the event with the highest version the replay read, so the snapshot's version names the events
      // it holds (the floor's and every one read above it). The last event folded can sit lower in a stream the replay
      // folds in origin order.
      var snapshotEventId = outcome.LastInStream.Position ?? lastSuccessfulEventId.Value;
      var afterReplayCommitSequence = await _eventStore.GetCommitSequenceAsync(
          snapshotEventId, cancellationToken);
      await _writeCadenceSnapshotAsync(
          streamId, perspectiveName,
          new CadenceSnapshot(snapshotEventId, afterReplayCommitSequence, snapshotBeforeWrite ?? _toSnapshotJson(updatedModel), outcome.CollectivesHeldThrough,
            outcome.StampsHeldThrough),
          _snapshotOptions.Value.MaxSnapshotsPerStream, cancellationToken);
      _eventsSinceLastSnapshot.TryRemove(streamId, out _);
      return null; // handed to the store
    }
    return snapshotBeforeWrite;
  }

  /// <summary>
  /// The rewind of an overwrite-only perspective (#1869): reads the stream as the full replay reads it, keeps only the
  /// last event in the order the full replay folds it (<see cref="global::Whizbang.Core.Perspectives.LastInReplayOrder"/>),
  /// applies that one to an empty model, and writes the row through the same write the full replay ends with. The
  /// events before it are read and counted, never held or applied, and no receptor runs for them. Each catch-up pass over
  /// events appended meanwhile does the same. Returns null when the last event cannot decide the row alone, before
  /// anything is written, and the caller folds the stream in full.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/OverwriteOnlyRewindTests.cs</tests>
  private async Task<PerspectiveCursorCompletion?> _replayLastEventOnlyAsync(
      Guid streamId,
      string perspectiveName,
      TPerspective perspective,
      global::Whizbang.Core.Perspectives.PerspectiveRowVersion rowVersion,
      Guid? replayFromEventId,
      Type[] eventTypes,
      CancellationToken cancellationToken) {
    var outcome = new ReplayOutcome {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      RowVersion = rowVersion,
      ReplayFromEventId = replayFromEventId,
      LastSuccessfulEventId = replayFromEventId,
    };
    var anchorEventId = replayFromEventId;
    var pass = 0;
    while (true) {
      pass++;
      if (pass > MAX_REWIND_CATCH_UP_ITERATIONS) {
        _logger.LogWarning(
            "Rewind for {PerspectiveName} stream {StreamId} hit MAX_REWIND_CATCH_UP_ITERATIONS ({Max}); breaking: sustained append rate exceeds apply rate, projection may still trail event-store HEAD until next claim cycle",
            perspectiveName, streamId, MAX_REWIND_CATCH_UP_ITERATIONS);
        break;
      }
      var read = new global::Whizbang.Core.Perspectives.LastInReplayOrder(
          await _streamOrderRuleAsync(cancellationToken), static e => e.GetCurrentScope()?.Scope is not null);
      var readAnchor = new global::Whizbang.Core.Perspectives.StreamReadAnchor();
      await foreach (var envelope in _eventStore.ReadPolymorphicAsync(streamId, anchorEventId, eventTypes, cancellationToken)) {
        if (!DecidesTheRowAlone(envelope.Payload)) {
          return null;
        }
        read.Offer(envelope);
        outcome.FirstStreamEvent ??= envelope;
        (outcome.FrontierEventId, outcome.FrontierCommitSequence) = _advanceFrontier(outcome.FrontierEventId, outcome.FrontierCommitSequence, envelope);
        outcome.LastInStream.Offer(envelope);
        readAnchor.Offer(envelope);
      }
      if (read.Count == 0) {
        break;
      }
      // #2994: the events kept cannot always say which is last (LastInReplayOrder); the stream is then folded in full.
      if (read.Last is not { } last || _applyAlone(perspective, streamId, last) is not { } applied) {
        return null;
      }
      outcome.UpdatedModel = applied;
      outcome.ProducedByApply = true;
      // #3028: an overwrite-only rewind keeps the stored record's life; a record it creates starts one at its event.
      outcome.LifeId ??= await _overwriteLifeIdAsync(streamId, rowVersion, last, cancellationToken);
      outcome.EventsProcessed += read.Count;
      outcome.LastSuccessfulEventId = last.MessageId.Value;
      outcome.LastSuccessfulEventType = PerspectiveRunnerTypeNames.Recorded(last.Payload.GetType());
      outcome.LastSuccessfulEventAt = _eventTime(last);
      // The last event read with a scope, which the read picked for having one.
      outcome.LastScope = read.LastMatching is { } scoped ? scoped.GetCurrentScope()!.Scope : outcome.LastScope;
      // #2379: the next pass reads after the event last in stream order, as the store places the anchor.
      anchorEventId = readAnchor.Next(anchorEventId);
      _logger.LogDebug(
          "Overwrite-only rewind of {PerspectiveName} stream {StreamId}: applied the last of {EventCount} event(s) read",
          perspectiveName, streamId, read.Count);
    }
    return await _finishReplayAsync(outcome, cancellationToken);
  }

  /// <summary>
  /// Applies an overwrite-only stream's last event to an empty model (#1869). Null when the Apply returns no model or
  /// throws: the row is then the events before it, which only the full fold applies (and logs, for a throw).
  /// </summary>
  private TModel? _applyAlone(TPerspective perspective, Guid streamId, MessageEnvelope<IEvent> envelope) {
    try {
      return _applyEvent(perspective, CreateEmptyModel(streamId), envelope.Payload, envelope.IsFirstInLocalStream).Item1;
    } catch (Exception applyEx) when (applyEx is not OperationCanceledException) {
      _logger.LogDebug(
          applyEx,
          "Apply of {EventType} threw on the last event of overwrite-only stream {StreamId}; the stream is replayed in full",
          global::Whizbang.Core.TypeNameFormatter.SimpleName(envelope.Payload.GetType()),
          streamId);
      return null;
    }
  }

  /// <summary>
  /// The replayed event last in stream order (#2366): the highest version read. A replay of a stream whose ids disagree
  /// with its versions (copies stored after a newer event) ends there, and the cursor reports it. Null when any event
  /// read carried no version, so the order is not known.
  /// </summary>
  private sealed class LastInStream {
    private Guid? _eventId;
    private long? _version;
    private bool _unversioned;

    public Guid? Position => _unversioned ? null : _eventId;

    public void Offer(MessageEnvelope<IEvent> envelope) {
      if (envelope.LocalStreamVersion is not long version) {
        _unversioned = true;
        return;
      }
      if (_version is null || version > _version.Value) {
        _version = version;
        _eventId = envelope.MessageId.Value;
      }
    }
  }

  /// <summary>What a replay folded, for the write that ends it (<see cref="_finishReplayAsync"/>).</summary>
  private sealed class ReplayOutcome {
    public Guid StreamId { get; set; }
    // #3028: the current record's life, the id of the event that started it; null until the replay creates the record.
    public Guid? LifeId { get; set; }
    public string PerspectiveName { get; set; } = string.Empty;
    public global::Whizbang.Core.Perspectives.PerspectiveRowVersion RowVersion { get; set; }
    public Guid? ReplayFromEventId { get; set; }
    public int EventsProcessed { get; set; }
    // #3360: the stream's own events read since the newest snapshot the replay holds: the one it started from, or its last
    // intermediate one. Collectives are other streams' events and are not counted.
    public int EventsSinceSnapshot { get; set; }
    public bool PendingPurge { get; set; }
    public Guid? PurgeEventId { get; set; }
    public TModel? UpdatedModel { get; set; }
    public bool ProducedByApply { get; set; }
    public Guid? LastSuccessfulEventId { get; set; }
    public string? LastSuccessfulEventType { get; set; }
    public DateTime? LastSuccessfulEventAt { get; set; }
    public PerspectiveScope? LastScope { get; set; }
    public bool Resurrected { get; set; }
    public bool StartedPurged { get; set; }
    public int PurgedEventsSkipped { get; set; }
    public Guid? FrontierEventId { get; set; }
    public long? FrontierCommitSequence { get; set; }
    // #2366: the replayed event last in stream order, the position the cursor reports.
    public LastInStream LastInStream { get; set; } = new();
    // The row at its last event, when collectives committed after that event folded into it (#1956).
    public JsonDocument? ModelAtLastEvent { get; set; }
    // How far the row held its collectives at its last event (#1963): the mark the replay's snapshot records.
    public long? CollectivesHeldThrough { get; set; }
    // The highest stamp the row held at its last event (#3028 I5): the stamp mark the replay's snapshot records.
    public long? StampsHeldThrough { get; set; }
    // #1970: false when the replay folded a collective still in flight; its snapshot is then not taken.
    public bool CollectivesSettled { get; set; } = true;
    // The first of the stream's own events the replay read (#2152, #2154): a row the replay inserts is dated at it, or at
    // the stream's recorded start when it does not begin the stream and the stream's first event is gone.
    public MessageEnvelope<IEvent>? FirstStreamEvent { get; set; }
    // #3063: the records the replay moves between lives, null while it moves none; the stream's own events it read, kept
    // for a perspective that keeps lives (the deleted records they reproduce are removed before they are written again);
    // the events skipped on a deleted stream, the undeletes refused, and whether a purge removed every life.
    public global::Whizbang.Core.Perspectives.PerspectiveLifeLedger<TModel>? Lives { get; set; }
    public List<MessageEnvelope<IEvent>>? Replayed { get; set; }
    public int DeletedEventsSkipped { get; set; }
    public int UndeleteConflicts { get; set; }
    public bool PurgedInReplay { get; set; }
    // #3028 I3: the applies this replay decided again, in the order it folded them; null while it decided none.
    public List<global::Whizbang.Core.Perspectives.RedecidedCollectiveEvent>? Redecisions { get; set; }
  }

  /// <summary>Where a replay starts: the snapshot's event, its archive mark and its collectives mark (#1963).</summary>
  private readonly record struct ReplayFrom(Guid? EventId, long? ReadThroughArchiveAfterVersion, long? CollectivesThroughSequence) {
    /// <summary>
    /// The highest stamp the start holds (#3028 I5): zero from the stream's start, the snapshot's mark from a snapshot,
    /// and null from a snapshot that records none.
    /// </summary>
    public long? StampMark { get => EventId is null ? 0 : _stampMark; init => _stampMark = value; }

    private readonly long? _stampMark;
  }

  /// <summary>
  /// How far a replayed row holds its collectives at its last stream event (#1963). The collectives folded since that
  /// event count once the next stream event is reached, because a snapshot is taken at a stream event; the ones folded
  /// after the last stream event are not in the snapshot (#1956).
  /// </summary>
  private sealed class CollectiveHold(bool foldsCollectives, long? start, bool startDescribed) {
    private long? _held = start;
    private long? _pending;
    private bool _pendingUnstamped;
    // A snapshot the replay started from, whose collectives no commit sequence describes (it records no mark and its event
    // carries none), leaves the replay's snapshots with no mark either.
    private bool _unstamped = !startDescribed;

    /// <summary>A collective folded; its commit sequence, or null when it has none.</summary>
    public void Fold(long? commitSequence) {
      if (commitSequence is long sequence) {
        _pending = _pending is long pending ? Math.Max(pending, sequence) : sequence;
      } else {
        _pendingUnstamped = true;
      }
    }

    /// <summary>A stream event folded: the collectives before it are held, and so is its own position.</summary>
    public void ReachEvent(long? commitSequence) {
      _held = _max(_max(_held, _pending), commitSequence);
      _unstamped |= _pendingUnstamped;
      _pending = null;
      _pendingUnstamped = false;
      if (StampMark is long held && _pendingStamp is long stamp) {
        StampMark = Math.Max(held, stamp);
      }
      _pendingStamp = null;
    }

    /// <summary>
    /// A stamp folded (#3028 I5): held once the next stream event is reached, as a collective is. A replay whose start
    /// records no stamp mark cannot say which stamps it holds, so its snapshots record none either.
    /// </summary>
    public void FoldStamp(long seq) => _pendingStamp = _pendingStamp is long pending ? Math.Max(pending, seq) : seq;

    /// <summary>The highest stamp the row holds at its last stream event: the stamp mark a snapshot there records.</summary>
    public long? StampMark { get; set; }

    private long? _pendingStamp;

    /// <summary>
    /// The mark a snapshot at the last stream event records: none for a model with no collectives, and none once an
    /// unstamped collective was folded.
    /// </summary>
    public long? Mark => foldsCollectives && !_unstamped ? _held : null;

    /// <summary>A folded collective was still in flight (#1970): the live sink may yet apply it to the row.</summary>
    public void MeetInFlight() => Settled = false;

    /// <summary>Whether no folded collective was in flight, so the replay's snapshots may be taken.</summary>
    public bool Settled { get; private set; } = true;

    private static long? _max(long? a, long? b) => a is long x && b is long y ? Math.Max(x, y) : a ?? b;
  }

  /// <summary>Hands the replay's row at its last event to the snapshot write, once.</summary>
  private static JsonDocument? _takeModelAtLastEvent(ReplayOutcome outcome) {
    var model = outcome.ModelAtLastEvent;
    outcome.ModelAtLastEvent = null;
    return model;
  }

  /// <summary>
  /// Whether a replay of this model folds collectives (#1956): a collective replay applier is registered and names a
  /// collective event for the model.
  /// </summary>
  // A fan-out's foreign events are, to a replay, other streams' events that change the row, as collectives are (#2621).
  private bool _modelHasCollectives() => _collectiveEventTypeNames().Count > 0 || _modelHasFanOuts();

  /// <summary>The stored event-type names of the model's collectives; none without a collective replay applier.</summary>
  private global::System.Collections.Generic.IReadOnlyList<string> _collectiveEventTypeNames() =>
      _collectiveReplayApplier?.CollectiveEventTypeNamesFor(
          global::Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(TModel)).Replace('+', '.')) ?? [];

  /// <summary>
  /// The highest stamp a snapshot of the row holds (#3028 I5), read from the store: every stamp of the row but those
  /// anchored at <paramref name="lastEventId"/>, or every stamp when it is null. None for a model with no collectives or a
  /// host whose applier keeps no stamps.
  /// </summary>
  private async Task<long?> _stampMarkAsync(Guid streamId, Guid? lastEventId, CancellationToken cancellationToken) =>
      _collectiveReplayApplier is not null && _modelHasCollectives()
        ? await _collectiveReplayApplier.StampMarkAsync(typeof(TModel), streamId, lastEventId, cancellationToken)
        : null;

  /// <summary>The collective snapshot fence, when a driver registered one (#1963).</summary>
  private global::Whizbang.Core.Perspectives.ICollectiveSnapshotFence? _collectiveSnapshotFence =>
      _serviceProvider.GetService<global::Whizbang.Core.Perspectives.ICollectiveSnapshotFence>();

  /// <summary>
  /// Whether a live snapshot of this row reads the collective fence (#1963): the model has collectives and a fence is
  /// registered. A model no collective changes, or a host with no fence, takes snapshots that record no mark.
  /// </summary>
  private bool _collectiveFenceApplies() => _collectiveSnapshotFence is not null && _modelHasCollectives();

  /// <summary>One read of the collective fence, with what the read after the write needs to ask it again.</summary>
  private sealed record CollectiveFenceRead(
      string? TenantId,
      global::System.Collections.Generic.IReadOnlyList<string> CollectiveEventTypes,
      global::Whizbang.Core.Perspectives.CollectiveSnapshotFenceReading Reading);

  /// <summary>The mark a snapshot records, or that it is deferred (#1963).</summary>
  private readonly record struct CollectiveMark(bool Deferred, long? ThroughSequence);

  /// <summary>Reads the fence for the row's tenant, before the row is read.</summary>
  private async Task<CollectiveFenceRead> _readCollectiveFenceAsync(string? tenantId, CancellationToken cancellationToken) {
    var types = _collectiveEventTypeNames();
    var reading = await _collectiveSnapshotFence!.ReadAsync(tenantId, types, afterSequence: null, cancellationToken);
    return new CollectiveFenceRead(tenantId, types, reading);
  }

  /// <summary>
  /// The fence's first read of a live apply, when <paramref name="eventsSinceSnapshot"/> and the batch's events may end it
  /// in a snapshot of a row with collectives (#1963); null otherwise, so a drain that takes no snapshot reads none. A
  /// rebuild reads none: it folds every collective in commit order, so its snapshot holds exactly the ones before its event.
  /// The row's tenant is its events', as a replay of the row takes it.
  /// </summary>
  private async Task<CollectiveFenceRead?> _readCollectiveFenceWhenDueAsync(
      int eventsSinceSnapshot,
      IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> events,
      CancellationToken cancellationToken) {
    var snapshotMayBeDue = events.Count > 0
        && _snapshotStore is not null && _snapshotOptions?.Value.Enabled == true
        && eventsSinceSnapshot + events.Count >= _snapshotCadence(_snapshotOptions.Value).Threshold;
    if (!snapshotMayBeDue
        || global::Whizbang.Core.Messaging.ProcessingModeAccessor.Current is global::Whizbang.Core.Messaging.ProcessingMode.Rebuild
        || !_collectiveFenceApplies()) {
      return null;
    }
    return await _readCollectiveFenceAsync(events[0].GetCurrentScope()?.Scope.TenantId, cancellationToken);
  }

  /// <summary>
  /// Reads the fence again after the row was read and written (#1963), and decides the snapshot's mark. The snapshot
  /// holds exactly the row's collectives stamped at or below the first read's mark when no collective of the row was in
  /// flight at the first read, and none is in flight, or was stamped past that mark, at the second. Otherwise it is
  /// deferred and counted. A store with no stamped event marks zero: no collective was complete.
  /// </summary>
  private async Task<CollectiveMark> _collectiveMarkAfterWriteAsync(
      CollectiveFenceRead before, string perspectiveName, Guid streamId, CancellationToken cancellationToken) {
    var mark = before.Reading.CompleteThroughSequence ?? 0;
    if (!before.Reading.CollectiveInFlight) {
      var after = await _collectiveSnapshotFence!.ReadAsync(before.TenantId, before.CollectiveEventTypes, mark, cancellationToken);
      if (!after.CollectiveInFlight) {
        return new CollectiveMark(Deferred: false, ThroughSequence: mark);
      }
    }
    _deferSnapshot(perspectiveName, streamId);
    return new CollectiveMark(Deferred: true, ThroughSequence: null);
  }

  /// <summary>Counts and logs a snapshot deferred because a collective of the row was in flight (#1963).</summary>
  private void _deferSnapshot(string perspectiveName, Guid streamId) {
    _serviceProvider.GetService<PerspectiveMetrics>()?.SnapshotsDeferred.Add(
        1, new KeyValuePair<string, object?>("perspective_name", perspectiveName));
    _logger.LogDebug(
        "Snapshot of {PerspectiveName} stream {StreamId} deferred: a collective of the row was in flight, so the snapshot could not say which collectives it holds; it stays due",
        perspectiveName,
        streamId);
  }

  /// <summary>
  /// The tenant whose collectives a replay pass folds (#1956): the tenant of the stream's events when the pass read any;
  /// on a first pass from a snapshot that read none, the tenant the row is stored under, when the store read the row. Not
  /// known otherwise, and the pass then folds no collective.
  /// </summary>
  private static (bool Known, string? TenantId) _collectiveTenant(
      global::System.Collections.Generic.List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> events,
      global::Whizbang.Core.Perspectives.PerspectiveApplyRead applyRead,
      bool firstPassFromASnapshot) {
    if (events.Count > 0) {
      return (true, events[0].GetCurrentScope()?.Scope.TenantId);
    }
    return firstPassFromASnapshot && applyRead.Version.State == global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Present
        ? (true, applyRead.Scope?.TenantId)
        : (false, null);
  }

  /// <inheritdoc/>
  public async Task BootstrapSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      Guid lastProcessedEventId,
      CancellationToken cancellationToken = default) =>
    _ = await TryBootstrapSnapshotAsync(streamId, perspectiveName, lastProcessedEventId, cancellationToken);

  // #2294: the bootstrap says what it did, so a caller that relies on the snapshot (the reap-driven pass) never counts a
  // snapshot that was not written.
  /// <inheritdoc/>
  public async Task<global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome> TryBootstrapSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      Guid lastProcessedEventId,
      CancellationToken cancellationToken = default) {

    if (_snapshotStore is null || _snapshotOptions?.Value.Enabled != true) {
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.SnapshotsOff;
    }

    // #1963: a bootstrap snapshot is a live row too, so a row with collectives reads the fence before the model and again
    // after it, for the tenant the row is stored under. A store that cannot say the row's tenant cannot be fenced, so the
    // snapshot is deferred to a later bootstrap.
    CollectiveFenceRead? collectiveFence = null;
    if (_collectiveFenceApplies()) {
      var applyRead = await _perspectiveStore.ReadForApplyAsync(streamId, cancellationToken);
      if (applyRead.Version.State != global::Whizbang.Core.Perspectives.PerspectiveRowVersionState.Present) {
        _deferSnapshot(perspectiveName, streamId);
        return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Deferred;
      }
      collectiveFence = await _readCollectiveFenceAsync(applyRead.Scope?.TenantId, cancellationToken);
    }

    // #3028 I5: the row as read holds every stamp of it, those anchored at its last event too. The mark is read before and
    // after the row, and a stamp recorded between the two defers the snapshot, which could not say whether it holds it.
    var stampMarkBefore = await _stampMarkAsync(streamId, lastEventId: null, cancellationToken);
    var model = await _perspectiveStore.GetByStreamIdAsync(streamId, cancellationToken);
    if (model is null) {
      // The perspective purged the row, an eviction removed it, or no event ever produced one: nothing to snapshot.
      _logger.LogInformation(
          "Bootstrap snapshot of {PerspectiveName} stream {StreamId} at event {EventId} not taken: the stream has no row to snapshot",
          perspectiveName, streamId, lastProcessedEventId);
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.RowMissing;
    }

    var collectiveMark = collectiveFence is { } fenceBefore
        ? await _collectiveMarkAfterWriteAsync(fenceBefore, perspectiveName, streamId, cancellationToken)
        : new CollectiveMark(Deferred: false, ThroughSequence: null);
    if (collectiveMark.Deferred) {
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Deferred;
    }
    if (stampMarkBefore != await _stampMarkAsync(streamId, lastEventId: null, cancellationToken)) {
      _deferSnapshot(perspectiveName, streamId);
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Deferred;
    }

    var snapshotData = _toSnapshotJson(model);
    // Slice 26.11 / production forensic G4: bootstrap must stamp commit_sequence so the bootstrap snapshot
    // participates in commit-sequence-anchored rewind lookups. Without this, every late event
    // would force a full replay because GetLatestSnapshotBeforeCommitSequenceAsync skips the
    // NULL-commit_sequence rows the legacy overload produced.
    var bootstrapCommitSequence = await _eventStore.GetCommitSequenceAsync(
        lastProcessedEventId, cancellationToken);
    await _snapshotStore.CreateSnapshotAsync(
        streamId, perspectiveName, lastProcessedEventId, bootstrapCommitSequence, snapshotData,
        new global::Whizbang.Core.Perspectives.CollectiveSnapshotMarks(collectiveMark.ThroughSequence, stampMarkBefore), cancellationToken);

    _logger.LogDebug(
        "Bootstrap snapshot created for {PerspectiveName} stream {StreamId} at event {EventId}",
        perspectiveName, streamId, lastProcessedEventId);
    return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Written;
  }

  // #2296: the reap-driven bootstrap is taken THROUGH the reap boundary, the last body the cycle is about to reap, not at
  // the cursor. A snapshot at the cursor was a rewind floor only for a late event placed after it: a late event below the
  // cursor found no floor once the bodies below were reaped, and an ephemeral perspective dropped it. The model as of the
  // boundary is folded from the floor below it (the latest snapshot, or the stream's start) through the boundary, from
  // bodies the coverage gate has kept, since every body above the latest snapshot is still stored. Nothing is written to
  // the row. At the cursor the row already is that model, so the bootstrap at the cursor is taken as before. A model with
  // collectives folds the row's collectives too (#2456), as a rewind from the same floor would: those placed before the
  // last of the stream's events through the boundary, and none placed after all of them.
  // #2456: the snapshot written at the reap boundary takes the slot, and the snapshots below or above it go: only the
  // boundary moves an ephemeral perspective's floor, and the stream keeps the one snapshot its cadence allows.
  /// <inheritdoc/>
  public async Task<global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome> TryBootstrapSnapshotThroughAsync(
      Guid streamId,
      string perspectiveName,
      Guid lastProcessedEventId,
      Guid boundaryEventId,
      CancellationToken cancellationToken = default) {
    var outcome = await _bootstrapThroughAsync(streamId, perspectiveName, lastProcessedEventId, boundaryEventId, cancellationToken);
    if (outcome == global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Written) {
      // A written snapshot means a snapshot store and enabled snapshot options.
      await _snapshotStore!.PruneOldSnapshotsAsync(
          streamId, perspectiveName, _snapshotCadence(_snapshotOptions!.Value).Retention, cancellationToken);
    }
    return outcome;
  }

  private async Task<global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome> _bootstrapThroughAsync(
      Guid streamId,
      string perspectiveName,
      Guid lastProcessedEventId,
      Guid boundaryEventId,
      CancellationToken cancellationToken) {
    if (boundaryEventId == lastProcessedEventId) {
      return await TryBootstrapSnapshotAsync(streamId, perspectiveName, lastProcessedEventId, cancellationToken);
    }
    if (_snapshotStore is null || _snapshotOptions?.Value.Enabled != true) {
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.SnapshotsOff;
    }

    // #2463: from the floor below the boundary, never a tip, so the floor never depends on a tip.
    var floor = await _snapshotStore.GetFloorSnapshotAsync(streamId, perspectiveName, boundaryEventId, cancellationToken);
    var (refused, model) = await _bootstrapFloorModelAsync(streamId, perspectiveName, boundaryEventId, floor, cancellationToken);
    if (refused) {
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Refused;
    }

    var read = new global::System.Collections.Generic.List<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>>();
    var events = floor is { ArchivedThroughVersion: not null, SnapshotVersion: int afterVersion }
        ? _eventStore.ReadPolymorphicThroughArchiveAsync(streamId, floor.SnapshotEventId, afterVersion, _handledEventTypes, cancellationToken)
        : _eventStore.ReadPolymorphicAsync(streamId, floor?.SnapshotEventId, _handledEventTypes, cancellationToken);
    await foreach (var envelope in events.WithCancellation(cancellationToken)) {
      read.Add(envelope);
    }
    if (read.Find(e => e.MessageId.Value == boundaryEventId) is not { LocalStreamVersion: long boundaryVersion }) {
      _logger.LogWarning(
          "Bootstrap snapshot of {PerspectiveName} stream {StreamId} through event {BoundaryEventId} not taken: the boundary event is not read with its stream version after the snapshot below it",
          perspectiveName, streamId, boundaryEventId);
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Refused;
    }

    // Every event up to the boundary, in the order a replay folds them (#2379).
    var through = global::Whizbang.Core.Perspectives.ReplayEventOrder.Order(
        [.. read.Where(e => e.LocalStreamVersion is long version && version <= boundaryVersion)],
        await _streamOrderRuleAsync(cancellationToken));
    // #2456: the row's collectives through the boundary, and the mark that says which ones the snapshot holds.
    var (folded, collectivesMark, collectivesStart) = await _collectivesThroughBoundaryAsync(streamId, floor, model is not null, through, cancellationToken);
    // The live apply's own fold (#2246), so the boundary model is folded exactly as the row was: a purge stays purged
    // unless an Apply resurrects it, an Apply that throws is skipped, and a scaffold no Apply returned is no model.
    var fold = new ApplyState {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      Perspective = _serviceProvider.GetRequiredService<TPerspective>(),
      UpdatedModel = model ?? CreateEmptyModel(streamId),
      HasWrittenUpdate = model is not null,
      PendingPurge = model is null && await _isPurgedAsync(streamId, perspectiveName, cancellationToken),
    };
    if (_modelHasFanOuts()) {
      collectivesMark = await _foldBoundaryWithFanOutsAsync(fold, folded, model, floor, collectivesStart!, cancellationToken);
    } else {
      _ = await _foldEventsAsync(fold, folded, fanOutKeys: null, enableEventSpans: false, [], throughLastOwnEvent: false, cancellationToken);
    }
    var purged = fold.PendingPurge;
    var producedByApply = fold.HasWrittenUpdate && fold.UpdatedModel is not null;
    model = fold.UpdatedModel;
    if (purged || !producedByApply) {
      _logger.LogInformation(
          "Bootstrap snapshot of {PerspectiveName} stream {StreamId} through event {BoundaryEventId} not taken: the stream has no row as of that event",
          perspectiveName, streamId, boundaryEventId);
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.RowMissing;
    }
    if (fold.CollectiveInFlight) {
      // #1970: a collective still in flight may yet reach the row live, so the snapshot could not say what it holds.
      _deferSnapshot(perspectiveName, streamId);
      return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Deferred;
    }

    var boundaryCommitSequence = await _eventStore.GetCommitSequenceAsync(boundaryEventId, cancellationToken);
    var snapshotData = _toSnapshotJson(model!);
    await _snapshotStore.CreateSnapshotAsync(
        streamId, perspectiveName, boundaryEventId, boundaryCommitSequence, snapshotData, collectivesMark, cancellationToken);
    _logger.LogDebug(
        "Bootstrap snapshot created for {PerspectiveName} stream {StreamId} through its reap boundary at event {EventId}",
        perspectiveName, streamId, boundaryEventId);
    return global::Whizbang.Core.Perspectives.SnapshotBootstrapOutcome.Written;
  }

  /// <summary>
  /// The model the reap-boundary bootstrap folds from: the floor's, or none for a fold from the stream's start. Refused,
  /// with a warning, when the floor cannot be read (the bodies below it may be reaped already, so a fold from the
  /// stream's start could not reproduce them), or when there is no floor and the stream's archived history was deleted.
  /// </summary>
  private async ValueTask<(bool Refused, TModel? Model)> _bootstrapFloorModelAsync(
      Guid streamId,
      string perspectiveName,
      Guid boundaryEventId,
      global::Whizbang.Core.Perspectives.PerspectiveSnapshotFloor? floor,
      CancellationToken cancellationToken) {
    if (floor is not null) {
      var model = await _fromSnapshotJsonAsync(floor.SnapshotData, cancellationToken);
      if (model is null) {
        _logger.LogWarning(
            "Bootstrap snapshot of {PerspectiveName} stream {StreamId} through event {BoundaryEventId} not taken: the snapshot below it at {FloorEventId} cannot be read, and the history it covers may be reaped",
            perspectiveName, streamId, boundaryEventId, floor.SnapshotEventId);
        return (true, null);
      }
      return (false, model);
    }
    if (await _deletedArchiveExtentAsync(streamId, cancellationToken) is not null) {
      _logger.LogWarning(
          "Bootstrap snapshot of {PerspectiveName} stream {StreamId} through event {BoundaryEventId} not taken: the stream's archived history was deleted, so a fold from its start would be partial",
          perspectiveName, streamId, boundaryEventId);
      return (true, null);
    }
    return (false, null);
  }

  /// <summary>
  /// The events the reap-boundary bootstrap folds, with the row's collectives among them, and the collectives mark its
  /// snapshot records (#2456). A model with no collectives folds the stream's events alone and records no mark. One with
  /// collectives takes them from the applier as a rewind from the same floor does: those committed past the floor's mark
  /// (or every one, from the stream's start), each placed after every stream event it was committed after (#2449). The
  /// fold ends at the last stream event: a collective placed after all of them was committed after every event through
  /// the boundary, so the snapshot at the boundary does not hold it, and a replay from the snapshot folds it. A collective
  /// placed before the stream's first event with no floor below had no row to reach live, so it is not folded either.
  /// </summary>
  private async Task<(global::System.Collections.Generic.IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> Folded, global::Whizbang.Core.Perspectives.CollectiveSnapshotMarks Marks, global::Whizbang.Core.Perspectives.CollectiveReplayStart? Start)> _collectivesThroughBoundaryAsync(
      Guid streamId,
      global::Whizbang.Core.Perspectives.PerspectiveSnapshotFloor? floor,
      bool fromARow,
      global::System.Collections.Generic.IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> through,
      CancellationToken cancellationToken) {
    if (!_modelHasCollectives()) {
      return (through, default, null);
    }
    long? startSequence = floor is null ? null : await _eventStore.GetCommitSequenceAsync(floor.SnapshotEventId, cancellationToken);
    // The tenant of the stream's events, as a replay pass that read some takes it (_collectiveTenant).
    var start = new global::Whizbang.Core.Perspectives.CollectiveReplayStart(through[0].GetCurrentScope()?.Scope.TenantId, floor?.SnapshotEventId, startSequence) {
      CollectivesThroughSequence = floor?.CollectivesThroughSequence,
      RowId = streamId,
      StampMark = floor is null ? 0 : floor.StampMark,
    };
    var merged = await _collectiveReplayApplier!.InterleaveAfterAsync(typeof(TModel), through, start, cancellationToken);
    var list = merged.ToList();
    var first = fromARow ? 0 : list.FindIndex(static e => e.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent);
    var last = list.FindLastIndex(static e => e.Payload is not global::Whizbang.Core.Messaging.ICollectiveEvent);
    var folded = list.GetRange(first, last - first + 1);
    return (folded, _collectivesMarkOf(floor, startSequence, folded), start);
  }

  /// <summary>
  /// The reap-boundary bootstrap's fold of a row a fan-out targets (#2621), and the collectives mark its snapshot records:
  /// the fan-outs the row's keys reach through the boundary, as a rewind from the same floor folds them. A key the floor's
  /// row holds brings those committed after the floor; a key an event sets, those committed after that event. The fold ends
  /// at the row's last own event, so the snapshot taken there holds none committed after it.
  /// </summary>
  private async Task<global::Whizbang.Core.Perspectives.CollectiveSnapshotMarks> _foldBoundaryWithFanOutsAsync(
      ApplyState fold,
      global::System.Collections.Generic.IReadOnlyList<MessageEnvelope<IEvent>> folded,
      TModel? floorModel,
      global::Whizbang.Core.Perspectives.PerspectiveSnapshotFloor? floor,
      global::Whizbang.Core.Perspectives.CollectiveReplayStart start,
      CancellationToken cancellationToken) {
    var events = new global::System.Collections.Generic.List<MessageEnvelope<IEvent>>(folded);
    var keys = new FanOutKeys();
    await _mergeTakenFanOutsAsync(events, 0, floorModel, keys, start, admit: null, cancellationToken);
    var foldedEvents = await _foldEventsAsync(fold, events, keys, enableEventSpans: false, [], throughLastOwnEvent: true, cancellationToken);
    return _collectivesMarkOf(floor, start.AfterCommitSequence, foldedEvents);
  }

  /// <summary>
  /// How far a row folded from <paramref name="floor"/> through <paramref name="folded"/> holds its collectives at its last
  /// stream event, by the rule a replay's own snapshot follows (#1963).
  /// </summary>
  private static global::Whizbang.Core.Perspectives.CollectiveSnapshotMarks _collectivesMarkOf(
      global::Whizbang.Core.Perspectives.PerspectiveSnapshotFloor? floor,
      long? startSequence,
      global::System.Collections.Generic.IReadOnlyList<global::Whizbang.Core.Observability.MessageEnvelope<global::Whizbang.Core.IEvent>> folded) {
    var heldStart = floor?.CollectivesThroughSequence ?? startSequence;
    var held = new CollectiveHold(foldsCollectives: true, heldStart, startDescribed: floor is null || heldStart is not null) {
      StampMark = floor is null ? 0 : floor.StampMark,
    };
    foreach (var envelope in folded) {
      if (envelope.Payload is global::Whizbang.Core.Perspectives.StampedCollectiveEvent stamped) {
        held.FoldStamp(stamped.Seq);
      } else if (envelope.Payload is global::Whizbang.Core.Messaging.ICollectiveEvent) {
        held.Fold(envelope.LocalCommitSequence);
      } else {
        held.ReachEvent(envelope.LocalCommitSequence);
      }
    }
    return new global::Whizbang.Core.Perspectives.CollectiveSnapshotMarks(held.Mark, held.StampMark);
  }

  /// <summary>
  /// Whether a snapshot the live apply or a replay would take must give way to the one the stream holds (#2456). An
  /// ephemeral perspective keeps one snapshot, its rewind floor, and the floor moves only to a point the grace window has
  /// closed on: the reap boundary, through the reap-driven bootstrap. A snapshot at the tip sits above bodies still inside
  /// the window, so it fills an empty slot but never replaces the snapshot there: replacing a boundary snapshot left a late
  /// event below the tip with no floor once the bodies under the boundary were reaped. A Sourced perspective's cadence is
  /// unchanged.
  /// </summary>
  /// <remarks>
  /// A perspective that keeps a tip snapshot (#2463) never gives way: its cadence writes the tip, beside the floor, and
  /// the store keeps the tip only above the floor.
  /// </remarks>
  private async Task<bool> _cadenceSnapshotSlotTakenAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken) =>
      _traits.IsEphemeral && !_traits.KeepsTipSnapshot
      && await _snapshotStore!.HasAnySnapshotAsync(streamId, perspectiveName, cancellationToken);

  /// <summary>
  /// Writes a snapshot the live apply or a replay takes on its cadence (#2463). A perspective that keeps a tip snapshot
  /// writes it as the stream's tip, which replaces the previous tip and never counts as a reap floor, so its floor stays
  /// where the reap-boundary bootstrap put it. Every other perspective writes it as before and prunes the stream to
  /// <paramref name="retention"/>.
  /// </summary>
  private async Task _writeCadenceSnapshotAsync(
      Guid streamId, string perspectiveName, CadenceSnapshot snapshot, int retention, CancellationToken cancellationToken) {
    if (_traits.KeepsTipSnapshot) {
      await _snapshotStore!.CreateTipSnapshotAsync(
          streamId, perspectiveName, snapshot.EventId, snapshot.CommitSequence, snapshot.Data, snapshot.Marks, cancellationToken);
      return;
    }
    await _snapshotStore!.CreateSnapshotAsync(
        streamId, perspectiveName, snapshot.EventId, snapshot.CommitSequence, snapshot.Data, snapshot.Marks, cancellationToken);
    await _snapshotStore.PruneOldSnapshotsAsync(streamId, perspectiveName, retention, cancellationToken);
  }

  /// <summary>
  /// A snapshot a cadence takes: its event, that event's commit sequence, the model, its collectives mark (#1963) and its
  /// stamp mark (#3028 I5).
  /// </summary>
  private readonly record struct CadenceSnapshot(
      Guid EventId, long? CommitSequence, JsonDocument Data, long? CollectivesThroughSequence, long? StampMark = null) {
    public global::Whizbang.Core.Perspectives.CollectiveSnapshotMarks Marks => new(CollectivesThroughSequence, StampMark);
  }

  // The snapshot cadence: every how many applied events a run snapshots, and how many snapshots a stream keeps.
  // Ephemeral perspectives snapshot on their own aggressive, single-slot cadence so a fresh rewind floor exists
  // within the grace window before consumed bodies are reaped; Sourced perspectives use the standard
  // cadence/retention. The generator injects the mode-appropriate settings here.
  // Asked only once snapshots are known to be on (#2469), so it takes the options rather than checking for none.
  private (int Threshold, int Retention) _snapshotCadence(PerspectiveSnapshotOptions options) {
    var snapshotThreshold = _traits.IsEphemeral
        ? options.EphemeralSnapshotEveryNEvents
        : options.SnapshotEveryNEvents;
    var snapshotRetention = _traits.IsEphemeral
        ? options.EphemeralMaxSnapshotsPerStream
        : options.MaxSnapshotsPerStream;
    return (snapshotThreshold, snapshotRetention);
  }

  // The snapshot of a model the write strips in place (issue #983), serialized before the write when snapshots are on. A
  // Split class model's promoted fields are stripped from the instance itself, so a snapshot taken after the write would
  // lack them and a rewind from it would write their defaults back. Null for every other model, whose snapshot after the
  // write is the model it applied.
  private JsonDocument? _snapshotBeforeWrite(TModel model) => _traits.SnapshotsBeforeWrite ? _toSnapshotJson(model) : null;

  #region SNAPSHOT_SERIALIZATION
  // Snapshot (de)serialization routes through the source-generated JSON type registry
  // (AOT-safe, no reflection): the perspective model type is registered in the consumer's
  // MessageJsonContext, and the registry's combined options also carry the WhizbangId
  // converters - so id-bearing models round-trip faithfully instead of collapsing to {}.
  // Lazily resolved so the registry is fully populated (via [ModuleInitializer]) on first use.
  private static global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<TModel>? _snapshotModelTypeInfo;
  private static global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<TModel> _snapshotTypeInfo =>
      _snapshotModelTypeInfo ??= (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<TModel>)
          global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(TModel));

  // Write: serialize the model with the current serialization logic, then stamp it with the
  // current serialization version so a future reader knows which implementation wrote it.
  private static JsonDocument _toSnapshotJson(TModel model) {
    using var modelDoc = JsonSerializer.SerializeToDocument(model, _snapshotTypeInfo);
    return global::Whizbang.Core.Perspectives.SnapshotEnvelope.Wrap(
        modelDoc.RootElement, global::Whizbang.Core.Serialization.SerializationVersion.CURRENT);
  }

  // Read: if the stored serialization version matches, deserialize the model; otherwise apply the
  // configured SnapshotUpgradePolicy. Returns null to signal "rebuild from events" (the caller
  // then falls back to a full replay, exactly as if no snapshot existed).
  // #2918: the keys the snapshot's sealed values name are cached before the synchronous converter reads them.
  private async ValueTask<TModel?> _fromSnapshotJsonAsync(JsonDocument doc, CancellationToken cancellationToken) {
    var policy = _snapshotOptions?.Value.UpgradePolicy
        ?? global::Whizbang.Core.Perspectives.SnapshotUpgradePolicy.RebuildFromEvents;
    var result = global::Whizbang.Core.Perspectives.SnapshotEnvelope.Read(
        doc, global::Whizbang.Core.Serialization.SerializationVersion.CURRENT, policy);
    if (result.Action != global::Whizbang.Core.Perspectives.SnapshotReadAction.UseModel) {
      return null;
    }
    await global::Whizbang.Core.DataProtection.ProtectedDocuments.PrefetchStoredKeysAsync(typeof(TModel), result.Model, cancellationToken);
    return JsonSerializer.Deserialize(result.Model.GetRawText(), _snapshotTypeInfo)!;
  }

  /// <summary>
  /// The one key seam of the runner's writes (#2918): resolves, in one asynchronous call, the keys a folded model's sealed
  /// members are written under, so nothing that later serializes the model (its row write, a snapshot, a held row, a save
  /// site added later) waits for the key store on a thread. Each fold calls it as it produces a model, so every model the
  /// runner holds has passed through it; a cache hit, every event after a stream's first, completes at once.
  /// </summary>
  private ValueTask _keysOfAsync(TModel? model, CancellationToken cancellationToken) =>
    _protectedPayloads.PrefetchModelKeysAsync(model, cancellationToken);
  #endregion
}
