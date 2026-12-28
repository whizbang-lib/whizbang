// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// The maintenance step that disposes of sealed streams once their grace has passed (#1734, WS-3 S5), routing on the
/// disposition (#1735, WS-3 S6), and that carries out the end-of-life policies of each stream type (#1740, WS-3 S11).
/// </summary>
/// <remarks>
/// <para>
/// Each run first tells the ledger which streams are runs (<see cref="IStreamDispositionLedger.DeclareRunStreamsAsync"/>,
/// #3359), so that no stream is ended by the policy of a type it was only recorded as. It then schedules up to <see cref="StreamLifecycleOptions.SweepBatchSize"/> sealed streams that have no
/// disposition yet, due <see cref="StreamLifecycleOptions.FinalizeGrace"/> after the later of the seal and now, and
/// takes up to the same number of due streams, oldest first. A stream a perspective still owes events, or that an active
/// destruction hold covers, is deferred for <see cref="MaintenanceWorkerOptions.DestructionRetryBackoffSeconds"/>.
/// </para>
/// <para>
/// A ready stream gets its final snapshot first: every perspective with a cursor on the stream that this host can run
/// snapshots its row at the cursor's event (<see cref="IPerspectiveRunner.BootstrapSnapshotAsync"/>), which is where an
/// <see cref="AppendToArchivedPolicy.NewGeneration"/> append resumes it. Then the <see cref="IDestructionHook"/> decides:
/// a cancel defers for the backoff, a defer moves the due time to its instant, a throw defers. Otherwise the disposition
/// it returns runs, or the stream type's <see cref="StreamTypeLifecycleOptions.Action"/> (Archive by default) when it
/// names none: Archive writes the whole stream through the <see cref="IArchiveStore"/>; Delete purges it
/// (<see cref="IStreamPurger"/>); Compact runs the registered <see cref="ICompactionHandler"/> and then purges;
/// CryptoShred, and Compact with no handler, defer and log why. A disposition that ran clears the schedule and fires the
/// PostDestruction hook; one that did not defers. An archive the seal gate holds (<c>awaiting_seal</c>) is recorded with
/// <see cref="IWorkCoordinator.RecordCutAwaitingSealAsync"/> so it is counted as held back, and forgotten on any other
/// answer (#2529). A cut the gate holds, an archive or a version-cap prefix, backs off by its own refusals in a row
/// (<see cref="HeldBackoff"/>, #2666), so held streams do not fill every batch the oldest-first pick takes; a seal that
/// advances past a held stream makes it due at once.
/// </para>
/// <para>
/// When <see cref="StreamLifecycleOptions.Enabled"/> is set and a stream type declares a trigger, the run then asks the
/// ledger which open streams a trigger picks (<see cref="IStreamDispositionLedger.GetPolicyCandidatesAsync"/>). A stream
/// picked whole (idle, age, tenant byte cap) goes the way a due sealed stream does, with the trigger's reason; a purge or
/// a compaction first seals it, only if nothing was appended since it was picked. A stream over its version cap first gets
/// the snapshots the cut needs (#3357: of each perspective whose newest lies in the prefix), then has its prefix cut by the
/// <see cref="IStreamPrefixTruncator"/>, and the cut is recorded. A run whose closed claim is missing is picked too once its
/// own stream shows it ended (#3355, <see cref="IStreamDispositionLedger.GetUnclosedRunsAsync"/>). A stream whose type closes its books
/// is read in the same readiness query; while it waits for the replay of appends it was restored for
/// (<see cref="StreamDispositionReadiness.AwaitingReplay"/>) the book-closing handler is not asked and the stream is
/// offered again after the backoff (#2808).
/// </para>
/// <para>
/// Up to <see cref="StreamLifecycleOptions.MaxStreamsInFlight"/> streams are in flight at once (#3379). One flow of control
/// does every stream's work but one part of it: sending an archive's objects to storage, which an archive store that can do
/// it ahead of the move (<see cref="IArchiveUploadAhead"/>) does without a connection. So uploads overlap, and the database is
/// used by one call at a time, on the connection the ledger keeps open for the run
/// (<see cref="IStreamDispositionLedger.KeepConnectionOpen"/>): the step can neither exhaust a pool nor wait for a slot it
/// holds itself. Each stream has a scope of its own, on the cycle's lane slot. A stream offered twice in a run waits for
/// itself, and the policies are asked only once every due stream is done with.
/// </para>
/// <para>
/// With <see cref="MaintenanceMetrics"/> registered (#3378), each stream disposed of or put off is counted by outcome or reason
/// and by what made it due, and each run ends by counting the streams that still wait, up to a cap
/// (<see cref="IStreamDispositionLedger.GetBacklogAsync"/>). A count that fails is logged and withdrawn; the run stands.
/// </para>
/// <para>
/// It runs in the maintenance cycle, so under the maintainer duty when role assignment manages it. One stream's failure
/// is logged and deferred, and never holds back the next stream. A run that is stopped waits for the uploads under way and
/// moves none of their streams, so each stream is disposed of or as it was.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionConcurrencyTests.cs</tests>
public sealed partial class StreamDispositionStep : IMaintenanceStep {
  /// <summary>The step's name in logs.</summary>
  public const string STEP_NAME = "stream-disposition";

  /// <summary>#3378: the most streams the count of what still waits counts, as the other backlog gauges' counts are capped.</summary>
  private const int BACKLOG_COUNT_CAP = 100_000;

  private static readonly IReadOnlyDictionary<Guid, StreamDispositionReadiness> _noReadiness = new Dictionary<Guid, StreamDispositionReadiness>();

  private readonly TimeProvider _timeProvider;
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="timeProvider">The clock due times are read and written from.</param>
  /// <param name="logger">Logs each stream's outcome.</param>
  public StreamDispositionStep(TimeProvider timeProvider, ILogger<StreamDispositionStep> logger) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(logger);
    _timeProvider = timeProvider;
    _logger = logger;
  }

  /// <summary>
  /// Builds the step from a host's services, as both drivers register it: on the host's <see cref="TimeProvider"/> when
  /// one is registered and the system clock otherwise, logging to the host's logger when it has logging.
  /// </summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static StreamDispositionStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new StreamDispositionStep(
      services.GetService<TimeProvider>() ?? TimeProvider.System,
      services.GetService<ILogger<StreamDispositionStep>>() ?? NullLogger<StreamDispositionStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => STEP_NAME;

  /// <summary>
  /// The longest a stream the seal gate holds waits between tries (#2666), unless the base backoff is longer. A seal that
  /// advances past the stream makes it due at once, so the cap bounds only how often a stream held for good is asked.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
  public static readonly TimeSpan MaxHeldBackoff = TimeSpan.FromDays(1);

  /// <summary>
  /// How long a stream whose cut the seal gate held waits before it is tried again (#2666): the base backoff for its
  /// first refusal, doubled for each further refusal in a row, up to <see cref="MaxHeldBackoff"/> (or the base, when that
  /// is longer). Held streams back off apart, so they stop filling every batch the oldest-first pick takes.
  /// </summary>
  /// <param name="backoff">The base backoff (<see cref="MaintenanceWorkerOptions.DestructionRetryBackoffSeconds"/>).</param>
  /// <param name="refusals">The cut's refusals in a row, this one included; 0 when nothing counted them.</param>
  /// <returns>The wait.</returns>
  /// <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs:HeldBackoff_IsTheBaseDoubledPerRefusalAfterTheFirst_CappedAtADay_OrAtTheBaseWhenThatIsLongerAsync</tests>
  public static TimeSpan HeldBackoff(TimeSpan backoff, int refusals) {
    var cap = backoff > MaxHeldBackoff ? backoff : MaxHeldBackoff;
    var grown = backoff.TotalSeconds * Math.Pow(2, Math.Clamp(refusals - 1, 0, 40));
    return grown < cap.TotalSeconds ? TimeSpan.FromSeconds(grown) : cap;
  }

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _timedAsync(context.Services, context.CancellationToken);
  }

  // #3378: however the run ends, how long it took is recorded.
  private async Task _timedAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var started = _timeProvider.GetTimestamp();
    try {
      await _runStepAsync(services, cancellationToken).ConfigureAwait(false);
    } finally {
      services.GetService<MaintenanceMetrics>()?.StreamDispositionDuration.Record(_timeProvider.GetElapsedTime(started).TotalMilliseconds);
    }
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    var run = new Run(
      services,
      services.GetRequiredService<IStreamDispositionLedger>(),
      services.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value,
      _timeProvider.GetUtcNow(),
      TimeSpan.FromSeconds(services.GetRequiredService<IOptions<MaintenanceWorkerOptions>>().Value.DestructionRetryBackoffSeconds),
      services.GetService<MaintenanceMetrics>());
    // #3379: the run's ledger and archive calls share one session, opened by the first of them.
    await using var kept = run.Ledger.KeepConnectionOpen();
    // #3359: which streams are runs comes first: nothing below decides about a stream whose recorded type may be wrong.
    _ = await run.Ledger.DeclareRunStreamsAsync(
      RunStreamDeclarations.All(), RunStreamDeclarations.Events(), run.Lifecycle.SweepBatchSize, run.Now, cancellationToken).ConfigureAwait(false);
    _ = await run.Ledger.ScheduleAsync(run.Lifecycle.FinalizeGrace, run.Lifecycle.SweepBatchSize, run.Now, cancellationToken).ConfigureAwait(false);
    var due = await run.Ledger.GetDueAsync(run.Now, run.Lifecycle.SweepBatchSize, cancellationToken).ConfigureAwait(false);
    await _eachStreamAsync(run, due, d => d.StreamId, _ => run.Trigger, (own, d) => _disposeAsync(own, d, cancellationToken), cancellationToken).ConfigureAwait(false);
    var policies = run.Lifecycle.Enabled ? run.Lifecycle.EndOfLifePolicies() : [];
    if (policies.Count > 0) {
      await _applyPoliciesAsync(run, policies, cancellationToken).ConfigureAwait(false);
    }
    if (run.Metrics is { } metrics) {
      await _countWaitingAsync(run.Ledger, metrics, policies, cancellationToken).ConfigureAwait(false);
    }
  }

  // #3378: what is left once the run is done, on the clock as it is then. One that cannot be counted is withdrawn, since a
  // count left standing reads as cleanup that stopped.
  private async Task _countWaitingAsync(IStreamDispositionLedger ledger, MaintenanceMetrics metrics, IReadOnlyList<StreamEndOfLifePolicy> policies, CancellationToken ct) {
    var now = _timeProvider.GetUtcNow();
    try {
      metrics.UpdateStreamDispositionBacklog(await ledger.GetBacklogAsync(policies, now, BACKLOG_COUNT_CAP, ct).ConfigureAwait(false), now);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      metrics.UpdateStreamDispositionBacklog(null, now);
      LogBacklogNotCounted(_logger, ex);
    }
  }

  // What one run reads once and every stream shares.
  private sealed record Run(
      IServiceProvider Services, IStreamDispositionLedger Ledger, StreamLifecycleOptions Lifecycle, DateTimeOffset Now, TimeSpan Backoff,
      MaintenanceMetrics? Metrics) {
    public DateTimeOffset RetryAt => Now + Backoff;

    // #3379: the scope Services are of, in the run a stream is handed.
    public AsyncServiceScope Scope { get; init; }

    // #3378: what made the stream due, in the run it is handed.
    public string Trigger { get; init; } = MaintenanceMetrics.FINALIZE_GRACE_TRIGGER;

    // Moves the stream's next try, and counts why.
    public async Task PutOffAsync(Guid streamId, string reason, DateTimeOffset until, CancellationToken ct) {
      await Ledger.SetDueAsync(streamId, until, ct).ConfigureAwait(false);
      Metrics?.RecordStreamPutOff(reason, Trigger);
    }

    // #2666: a cut the seal gate held backs off by its own refusals in a row.
    public DateTimeOffset HeldUntil(int refusals) => Now + HeldBackoff(Backoff, refusals);
  }

  // What running a disposition came to: what it did (a StreamDispositionOutcome) and to how many events, or why it did
  // nothing and, for an archive the seal gate held, its refusals in a row.
  private readonly record struct Outcome(string? Did, long Events, string PutOffReason = "", int? HeldRefusals = null) {
    public static Outcome PutOff(string reason, int? heldRefusals = null) => new(null, 0, reason, heldRefusals);
  }

  // A stream an end-of-life policy picked open: it is sealed before a purge or a compaction, only at the version seen.
  private sealed record OpenStreamGuard(long LastVersion, StreamEndOfLifeTrigger Trigger);

  // #3379: an archive whose objects are on their way to storage: what is left to do once they are there, in the stream's own
  // scope.
  private sealed record InFlight(Run Run, AsyncServiceScope Scope, DestructionContext Context, IDestructionHook? Hook, IArchiveUploadAhead Store, ArchiveUpload Upload) {
    public required Task Sent { get; init; }
  }

  // #3379: every stream in turn, on this one flow; only the uploads run beside it, up to the limit less the stream being
  // worked on. However it ends, no upload outlives it.
  private async Task _eachStreamAsync<T>(Run run, IReadOnlyList<T> streams, Func<T, Guid> idOf, Func<T, string> triggerOf, Func<Run, T, Task<InFlight?>> work,
      CancellationToken ct) {
    // Configuration refuses a limit below 1; one set in code reads as 1.
    var limit = Math.Max(1, run.Lifecycle.MaxStreamsInFlight);
    var inFlight = new List<InFlight>();
    try {
      foreach (var stream in streams) {
        var streamId = idOf(stream);
        while (inFlight.Count >= limit || inFlight.Exists(f => f.Upload.StreamId == streamId)) {
          await _finishNextAsync(inFlight, ct).ConfigureAwait(false);
        }
        if (await _startAsync(run with { Trigger = triggerOf(stream) }, stream, streamId, work, ct).ConfigureAwait(false) is { } sending) {
          inFlight.Add(sending);
        }
      }
      while (inFlight.Count > 0) {
        await _finishNextAsync(inFlight, ct).ConfigureAwait(false);
      }
    } finally {
      foreach (var abandoned in inFlight) {
        await abandoned.Sent.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await abandoned.Scope.DisposeAsync().ConfigureAwait(false);
      }
    }
  }

  // One stream's work in a scope of its own, which lives on only while its objects are being sent.
  private async Task<InFlight?> _startAsync<T>(Run run, T stream, Guid streamId, Func<Run, T, Task<InFlight?>> work, CancellationToken ct) {
    var scope = MaintenanceLaneScope.CreateChildOf(run.Services);
    var own = run with { Services = scope.ServiceProvider, Scope = scope };
    InFlight? sending = null;
    try {
      await _guardedAsync(own, streamId, async () => sending = await work(own, stream).ConfigureAwait(false), ct).ConfigureAwait(false);
    } finally {
      if (sending is null) {
        await scope.DisposeAsync().ConfigureAwait(false);
      }
    }
    return sending;
  }

  // Waits for whichever upload ends first and finishes its stream: the move with its guards, then the record and the hook.
  private async Task _finishNextAsync(List<InFlight> inFlight, CancellationToken ct) {
    var ended = await Task.WhenAny(inFlight.Select(f => f.Sent)).ConfigureAwait(false);
    var next = inFlight.Find(f => f.Sent == ended)!;
    inFlight.Remove(next);
    await using (next.Scope.ConfigureAwait(false)) {
      await _guardedAsync(next.Run, next.Upload.StreamId, async () => {
        await next.Sent.ConfigureAwait(false);
        var written = await next.Store.WriteAsync(next.Upload, ct).ConfigureAwait(false);
        var outcome = await _archivedAsync(next.Run, next.Upload.StreamId, written, ct).ConfigureAwait(false);
        await _settleAsync(next.Run, next.Context, next.Hook, outcome, ct).ConfigureAwait(false);
      }, ct).ConfigureAwait(false);
    }
  }

  // One stream's work: a failure is logged and the stream deferred for the backoff; a shutdown propagates.
  private async Task _guardedAsync(Run run, Guid streamId, Func<Task> work, CancellationToken ct) {
    try {
      await work().ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogDispositionThrew(_logger, streamId, ex);
      await run.PutOffAsync(streamId, StreamPutOffReason.FAILED, run.RetryAt, ct).ConfigureAwait(false);
    }
  }

  // A due sealed stream: cleared when it is done already, deferred while it cannot go, otherwise destroyed by its type's
  // declared disposition.
  private async Task<InFlight?> _disposeAsync(Run run, DueStreamDisposition due, CancellationToken ct) {
    if (due.Readiness == StreamDispositionReadiness.Done) {
      await run.Ledger.SetDueAsync(due.StreamId, null, ct).ConfigureAwait(false);
      return null;
    }
    var context = new DestructionContext {
      Reason = DestructionReason.FinalizeGraceElapsed,
      Granularity = DestructionGranularity.Stream,
      StreamId = due.StreamId,
      DeclaredDefault = run.Lifecycle.ActionFor(due.StreamType).ToDisposition(),
    };
    return await _destroyAsync(run, context, due.Readiness, guard: null, ct).ConfigureAwait(false);
  }

  // The end-of-life policies: the streams a trigger picks, whole or by their prefix.
  private async Task _applyPoliciesAsync(Run run, IReadOnlyList<StreamEndOfLifePolicy> policies, CancellationToken ct) {
    var picked = await run.Ledger.GetPolicyCandidatesAsync(policies, run.Now, run.Lifecycle.SweepBatchSize, ct).ConfigureAwait(false);
    IReadOnlyList<StreamPolicyCandidate> candidates = [.. picked, .. await _endedRunsAsync(run, policies, run.Lifecycle.SweepBatchSize - picked.Count, ct).ConfigureAwait(false)];
    // Readiness gates a destruction, so a stream ended whole is asked. Closing the books destroys nothing, but its seal waits
    // for a restored stream's replay (#2808), so a stream whose type closes them is asked too, in the same one read, and
    // the handler is not asked for books the closer would refuse.
    var asked = candidates
      .Where(c => run.Lifecycle.ActionFor(c.StreamType) == StreamLifecycleAction.CloseBooks || c.Trigger != StreamEndOfLifeTrigger.VersionCap)
      .Select(c => c.StreamId)
      .ToList();
    var readiness = asked.Count == 0 ? _noReadiness : await run.Ledger.GetReadinessAsync(asked, ct).ConfigureAwait(false);
    await _eachStreamAsync(run, candidates, c => c.StreamId, c => c.Trigger.ToString(), (own, c) => _endOfLifeAsync(own, c, readiness, ct), ct).ConfigureAwait(false);
  }

  // #3355: the runs with no closed claim whose own stream shows they ended, up to what is left of the batch. A run that
  // finished before closed claims were taken has none, and is ended as one that has. One still open, or with a message still
  // waiting, is put off for a day: it stays, and the oldest-first pick moves on to the next.
  private async Task<List<StreamPolicyCandidate>> _endedRunsAsync(Run run, IReadOnlyList<StreamEndOfLifePolicy> policies, int limit, CancellationToken ct) {
    var ended = new List<StreamPolicyCandidate>();
    if (limit <= 0) {
      return ended;
    }
    foreach (var unclosed in await run.Ledger.GetUnclosedRunsAsync(policies, run.Now, run.Lifecycle.EndedRunGrace, limit, ct).ConfigureAwait(false)) {
      if (unclosed.State == UnclosedRunState.Ended) {
        ended.Add(unclosed.Stream);
        continue;
      }
      var askedAgainAt = run.Now + MaxHeldBackoff;
      LogRunNotEnded(_logger, unclosed.Stream.StreamId, unclosed.State, askedAgainAt);
      var why = unclosed.State == UnclosedRunState.Open ? StreamPutOffReason.RUN_OPEN : StreamPutOffReason.RUN_WORK_PENDING;
      await (run with { Trigger = unclosed.Stream.Trigger.ToString() }).PutOffAsync(unclosed.Stream.StreamId, why, askedAgainAt, ct).ConfigureAwait(false);
    }
    return ended;
  }

  // One picked stream: its books closed when its type says so (#1741), else its prefix cut or the whole stream ended.
  private async Task<InFlight?> _endOfLifeAsync(Run run, StreamPolicyCandidate candidate, IReadOnlyDictionary<Guid, StreamDispositionReadiness> readiness, CancellationToken ct) {
    if (run.Lifecycle.ActionFor(candidate.StreamType) == StreamLifecycleAction.CloseBooks) {
      await _closeBooksAsync(run, candidate, readiness, ct).ConfigureAwait(false);
      return null;
    }
    if (candidate.Trigger == StreamEndOfLifeTrigger.VersionCap) {
      await _cutPrefixAsync(run, candidate, ct).ConfigureAwait(false);
      return null;
    }
    return await _endWholeAsync(run, candidate, readiness.GetValueOrDefault(candidate.StreamId, StreamDispositionReadiness.Blocked), ct).ConfigureAwait(false);
  }

  // Closing the books by policy (#1741): the developer's handler supplies the closing summary and the opening balance, and
  // the closer appends the summary, seals the stream and opens its successor in one transaction. A handler not ready
  // defers the stream; a close the closer refuses (appended meanwhile, sealed, archived) is logged, and the next cycle
  // decides afresh.
  private async Task _closeBooksAsync(Run run, StreamPolicyCandidate candidate, IReadOnlyDictionary<Guid, StreamDispositionReadiness> readiness,
      CancellationToken ct) {
    // #2808: while the stream waits for the replay of appends it was restored for, the closer would refuse to seal it; the
    // application's handler is not asked, and the stream is offered again after the backoff. Only this wait stops a close:
    // the destruction gates guard the sealed predecessor's own disposition later.
    if (readiness.GetValueOrDefault(candidate.StreamId, StreamDispositionReadiness.Ready) == StreamDispositionReadiness.AwaitingReplay) {
      LogBooksAwaitReplay(_logger, candidate.StreamId, run.RetryAt);
      await run.PutOffAsync(candidate.StreamId, ArchiveStatus.AWAITING_REPLAY, run.RetryAt, ct).ConfigureAwait(false);
      return;
    }
    var handler = run.Services.GetService<IBookClosingHandler>();
    var closer = run.Services.GetService<IBookCloser>();
    if (handler is null || closer is null) {
      LogCannotCloseBooks(_logger, candidate.StreamId, handler is null ? nameof(IBookClosingHandler) : nameof(IBookCloser), run.RetryAt);
      await run.PutOffAsync(candidate.StreamId, StreamPutOffReason.UNAVAILABLE, run.RetryAt, ct).ConfigureAwait(false);
      return;
    }
    var books = await handler.PrepareAsync(
      new BookClosingContext(candidate.StreamId, candidate.StreamType, _reasonOf(candidate.Trigger), candidate.LastVersion), ct).ConfigureAwait(false);
    if (books is null) {
      LogBooksNotPrepared(_logger, candidate.StreamId, run.RetryAt);
      await run.PutOffAsync(candidate.StreamId, StreamPutOffReason.BOOKS_NOT_PREPARED, run.RetryAt, ct).ConfigureAwait(false);
      return;
    }
    var result = await books.CloseWithAsync(closer, candidate.StreamId, ct).ConfigureAwait(false);
    LogBooksClosed(_logger, candidate.StreamId, result.Status, result.SuccessorStreamId);
    if (result.Status != BookCloseStatus.Closed) {
      run.Metrics?.RecordStreamPutOff(StreamPutOffReason.BOOKS_NOT_CLOSED, run.Trigger);
    }
  }

  // A stream a whole-stream trigger picked: the trigger's reason, the type's action, and the seal guard.
  private Task<InFlight?> _endWholeAsync(Run run, StreamPolicyCandidate candidate, StreamDispositionReadiness readiness, CancellationToken ct) {
    var context = new DestructionContext {
      Reason = _reasonOf(candidate.Trigger),
      Granularity = DestructionGranularity.Stream,
      StreamId = candidate.StreamId,
      DeclaredDefault = run.Lifecycle.ActionFor(candidate.StreamType).ToDisposition(),
    };
    return _destroyAsync(run, context, readiness, new OpenStreamGuard(candidate.LastVersion, candidate.Trigger), ct);
  }

  // A stream over its version cap: the snapshots the cut needs are taken first (#3357), then the truncator cuts the prefix
  // (its own gates, hook and compaction), and a cut that happened is recorded so the next cycle counts only the versions
  // above it.
  private async Task _cutPrefixAsync(Run run, StreamPolicyCandidate candidate, CancellationToken ct) {
    if (run.Services.GetService<IStreamPrefixTruncator>() is not { } truncator) {
      LogNoTruncator(_logger, candidate.StreamId, run.RetryAt);
      await run.PutOffAsync(candidate.StreamId, StreamPutOffReason.UNAVAILABLE, run.RetryAt, ct).ConfigureAwait(false);
      return;
    }
    var through = candidate.ThroughVersion!.Value;
    if (!await _takeCutSnapshotsAsync(run, candidate.StreamId, through, ct).ConfigureAwait(false)) {
      LogPrefixNotCut(_logger, candidate.StreamId, through, ArchiveStatus.SNAPSHOT_IN_RANGE, run.RetryAt);
      await run.PutOffAsync(candidate.StreamId, ArchiveStatus.SNAPSHOT_IN_RANGE, run.RetryAt, ct).ConfigureAwait(false);
      return;
    }
    var result = await truncator.TruncateAsync(
      candidate.StreamId, through, run.Lifecycle.ActionFor(candidate.StreamType).ToDisposition(), DestructionReason.VersionCapExceeded, ct)
      .ConfigureAwait(false);
    if (string.Equals(result.Status, "truncated", StringComparison.Ordinal)) {
      await run.Ledger.SetTruncatedThroughAsync(candidate.StreamId, through, ct).ConfigureAwait(false);
      run.Metrics?.RecordStreamDisposed(StreamDispositionOutcome.TRUNCATED, run.Trigger, result.EventsTruncated);
      return;
    }
    var retryAt = string.Equals(result.Status, ArchiveStatus.AWAITING_SEAL, StringComparison.Ordinal)
      ? run.HeldUntil(result.HeldRefusals)
      : run.RetryAt;
    LogPrefixNotCut(_logger, candidate.StreamId, through, result.Status, retryAt);
    await run.PutOffAsync(candidate.StreamId, result.Status, retryAt, ct).ConfigureAwait(false);
  }

  // #3357: the snapshots a cut through `through` needs. An archiving cut refuses a prefix that holds a perspective's newest
  // snapshot, and a purging one removes it, while a stream nobody writes to never gets a newer one by itself; so each
  // perspective with none above the cut has its row snapshotted at the stream's newest event, and nothing is taken of the
  // others. False when the cut must wait: a perspective whose newest snapshot it would take is behind the stream, its
  // collectives were moving, its snapshot was refused, or the stream was appended to while its row was read. A
  // perspective with no snapshot at all holds nothing back, nor does one that will never have a newer one (no runner here,
  // no row, snapshots off): the truncate's own rules decide, as they did.
  private static async Task<bool> _takeCutSnapshotsAsync(Run run, Guid streamId, long through, CancellationToken ct) {
    if (run.Services.GetService<IPerspectiveRunnerRegistry>() is not { } registry) {
      return true;
    }
    var clear = true;
    foreach (var needed in await run.Ledger.GetPrefixCutSnapshotsAsync(streamId, through, ct).ConfigureAwait(false)) {
      if (registry.GetRunner(needed.PerspectiveName, run.Services) is { } runner
          && !await _snapshotAboveCutAsync(run.Ledger, runner, streamId, needed, ct).ConfigureAwait(false)) {
        clear &= !needed.HoldsTheCut;
      }
    }
    return clear;
  }

  // One perspective's snapshot at the stream's newest event: false when one is still to come.
  private static async Task<bool> _snapshotAboveCutAsync(
      IStreamDispositionLedger ledger, IPerspectiveRunner runner, Guid streamId, PrefixCutSnapshot needed, CancellationToken ct) {
    if (needed.SnapshotEventId is not { } newest) {
      return false;
    }
    return await runner.TryBootstrapSnapshotAsync(streamId, needed.PerspectiveName, newest, ct).ConfigureAwait(false) switch {
      SnapshotBootstrapOutcome.Written or SnapshotBootstrapOutcome.NotReported =>
        await ledger.KeepPrefixCutSnapshotAsync(streamId, needed.PerspectiveName, newest, ct).ConfigureAwait(false),
      SnapshotBootstrapOutcome.RowMissing or SnapshotBootstrapOutcome.SnapshotsOff => true,
      // Put off or refused: nothing was written, so what the prefix holds is still the only place to rewind from.
      _ => false,
    };
  }

  // Destroys one stream: deferred while it cannot go; otherwise its final snapshot, the PreDestruction hook, the seal
  // guard of a stream picked open, the disposition, and the PostDestruction hook. An archive whose objects can be sent ahead
  // of its move (#3379) is returned in flight, and _finishNextAsync does the rest.
  private async Task<InFlight?> _destroyAsync(Run run, DestructionContext context, StreamDispositionReadiness readiness, OpenStreamGuard? guard, CancellationToken ct) {
    var streamId = context.StreamId!.Value;
    if (readiness != StreamDispositionReadiness.Ready) {
      LogNotReady(_logger, streamId, readiness, run.RetryAt);
      await run.PutOffAsync(streamId, _reasonOf(readiness), run.RetryAt, ct).ConfigureAwait(false);
      return null;
    }
    await _takeFinalSnapshotsAsync(run.Services, run.Ledger, streamId, ct).ConfigureAwait(false);

    var hook = run.Services.GetService<IDestructionHook>();
    var decision = hook is null
      ? DestructionResult.Proceed()
      : await hook.OnBeforeDestructionAsync(context, ct).ConfigureAwait(false);
    if (decision.Cancel || decision.DeferUntil.HasValue) {
      var until = decision.DeferUntil ?? run.RetryAt;
      LogVetoed(_logger, streamId, until);
      await run.PutOffAsync(streamId, decision.Cancel ? StreamPutOffReason.HOOK_CANCELED : StreamPutOffReason.HOOK_DEFERRED, until, ct).ConfigureAwait(false);
      return null;
    }
    var disposition = decision.Disposition ?? context.DeclaredDefault;
    // #2980: a stream is crypto-shredded once every key its protected events are sealed under is destroyed; until then, or
    // when that cannot be told, it is deferred, before anything seals it. A key store that does not answer throws, deferring it.
    if (disposition == Disposition.CryptoShred && await _keysStillLiveAsync(run.Services, streamId, ct).ConfigureAwait(false)) {
      LogUnavailable(_logger, streamId, disposition, "a subject key one of its events is sealed under is not destroyed, or cannot be checked");
      await run.PutOffAsync(streamId, StreamPutOffReason.KEYS_LIVE, run.RetryAt, ct).ConfigureAwait(false);
      return null;
    }
    if (guard is not null && !await _sealIfStillUnchangedAsync(run, streamId, disposition, guard, ct).ConfigureAwait(false)) {
      return null;
    }
    if (disposition == Disposition.Archive && run.Lifecycle.MaxStreamsInFlight > 1
        && run.Services.GetRequiredService<IArchiveStore>() is IArchiveUploadAhead ahead
        && await ahead.ReadForUploadAsync(streamId, ct).ConfigureAwait(false) is { } upload) {
      return new InFlight(run, run.Scope, context, hook, ahead, upload) { Sent = upload.SendAsync(ct) };
    }
    await _settleAsync(run, context, hook, await _runAsync(run, disposition, context, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    return null;
  }

  // Records what the disposition came to: put off when it did not run; otherwise the schedule is cleared before the
  // PostDestruction hook, so a slow or failing notification never leaves a disposed stream scheduled.
  private async Task _settleAsync(Run run, DestructionContext context, IDestructionHook? hook, Outcome outcome, CancellationToken ct) {
    var streamId = context.StreamId!.Value;
    if (outcome.Did is not { } did) {
      await run.PutOffAsync(streamId, outcome.PutOffReason, outcome.HeldRefusals is { } refusals ? run.HeldUntil(refusals) : run.RetryAt, ct)
        .ConfigureAwait(false);
      return;
    }
    run.Metrics?.RecordStreamDisposed(did, run.Trigger, outcome.Events);
    await run.Ledger.SetDueAsync(streamId, null, ct).ConfigureAwait(false);
    if (hook is not null) {
      await _announceAsync(hook, context, ct).ConfigureAwait(false);
    }
  }

  // PostDestruction: a failure is logged and changes nothing, because the disposition already ran.
  private async Task _announceAsync(IDestructionHook hook, DestructionContext context, CancellationToken ct) {
    try {
      await hook.OnAfterDestructionAsync(context, ct).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogPostHookThrew(_logger, context.StreamId!.Value, ex);
    }
  }

  // Whether the stream's events still hold data nobody erased: the whole stream's events, asked of the key store. With no
  // coordinator to list them, it cannot be told, so the stream stays.
  private static async Task<bool> _keysStillLiveAsync(IServiceProvider services, Guid streamId, CancellationToken ct) {
    if (services.GetService<IWorkCoordinator>() is not { } coordinator) {
      return true;
    }
    var targets = await coordinator.GetStreamTruncateTargetsAsync(streamId, long.MaxValue, ct).ConfigureAwait(false);
    return await CryptoShredKeys.LiveAsync(services, targets, ct).ConfigureAwait(false) > 0;
  }

  // A purge, or a compaction that will run, of a stream picked open seals it first, and only when nothing was appended
  // since it was picked: an append in between is stored before the seal (which is then refused) or refused by it, so it is
  // never purged unseen. An archive is reversible and its stream may be appended to again under its AppendToArchived
  // policy, so it is not sealed. True when the disposition may run.
  private async Task<bool> _sealIfStillUnchangedAsync(Run run, Guid streamId, Disposition disposition, OpenStreamGuard guard, CancellationToken ct) {
    var destroysDetail = disposition is Disposition.Delete or Disposition.CryptoShred
      || (disposition == Disposition.Compact && run.Services.GetService<ICompactionHandler>() is not null);
    if (!destroysDetail) {
      return true;
    }
    var reason = $"End-of-life policy ({guard.Trigger}): the stream is {(disposition == Disposition.Delete ? "purged" : "compacted")}";
    if (await run.Ledger.SealIfUnchangedAsync(streamId, guard.LastVersion, reason, run.Now, ct).ConfigureAwait(false)) {
      return true;
    }
    LogAppendedSincePicked(_logger, streamId, guard.Trigger);
    run.Metrics?.RecordStreamPutOff(StreamPutOffReason.APPENDED_SINCE, run.Trigger);
    return false;
  }

  // #3378: a stream that was not ready, in the words an archive store uses for the same gates.
  private static string _reasonOf(StreamDispositionReadiness readiness) => readiness switch {
    StreamDispositionReadiness.Held => ArchiveStatus.HELD,
    StreamDispositionReadiness.AwaitingReplay => ArchiveStatus.AWAITING_REPLAY,
    _ => ArchiveStatus.BLOCKED,
  };

  private static DestructionReason _reasonOf(StreamEndOfLifeTrigger trigger) => trigger switch {
    StreamEndOfLifeTrigger.MaxAge => DestructionReason.MaxAgeReached,
    StreamEndOfLifeTrigger.TenantByteCap => DestructionReason.TenantByteCapExceeded,
    StreamEndOfLifeTrigger.VersionCap => DestructionReason.VersionCapExceeded,
    _ => DestructionReason.IdleTtlElapsed,
  };

  // The final snapshot: each perspective with a cursor on the stream that this host can run snapshots its row at the
  // cursor's event. A perspective this host has no runner for, or a cursor at no event, is skipped; a NewGeneration
  // append to the stream then reads as AutoRestore, which loses nothing.
  private static async Task _takeFinalSnapshotsAsync(IServiceProvider services, IStreamDispositionLedger ledger, Guid streamId, CancellationToken ct) {
    var registry = services.GetService<IPerspectiveRunnerRegistry>();
    if (registry is null) {
      return;
    }
    foreach (var cursor in await ledger.GetCursorsAsync(streamId, ct).ConfigureAwait(false)) {
      if (cursor.LastEventId is not { } eventId || registry.GetRunner(cursor.PerspectiveName, services) is not { } runner) {
        continue;
      }
      await runner.BootstrapSnapshotAsync(streamId, cursor.PerspectiveName, eventId, ct).ConfigureAwait(false);
    }
  }

  // Runs the disposition; whether it ran, and an archive the seal gate held with its refusals in a row.
  private async Task<Outcome> _runAsync(Run run, Disposition disposition, DestructionContext context, CancellationToken ct) {
    var services = run.Services;
    var streamId = context.StreamId!.Value;
    switch (disposition) {
      case Disposition.Archive:
        var written = await services.GetRequiredService<IArchiveStore>().WriteAsync(ArchiveBatch.WholeStream(streamId), ct).ConfigureAwait(false);
        return await _archivedAsync(run, streamId, written, ct).ConfigureAwait(false);
      case Disposition.Delete:
      case Disposition.CryptoShred:
        return new Outcome(StreamDispositionOutcome.PURGED, await _purgeAsync(services, streamId, context.Reason, ct).ConfigureAwait(false));
      case Disposition.Compact when services.GetService<ICompactionHandler>() is { } compactor:
        await compactor.CompactAsync(context, ct).ConfigureAwait(false);
        return new Outcome(StreamDispositionOutcome.COMPACTED, await _purgeAsync(services, streamId, context.Reason, ct).ConfigureAwait(false));
      default:
        LogUnavailable(_logger, streamId, disposition,
          "it needs an ICompactionHandler registered, and none is");
        return Outcome.PutOff(StreamPutOffReason.UNAVAILABLE);
    }
  }

  // What a whole-stream archive came to. #2529: one the seal gate holds is recorded as awaiting it, as the truncator records a prefix
  // cut (#2365), so eligible_not_yet_deleted counts it; any other answer forgets the stream. #2666: the record counts the
  // refusals in a row, which the stream backs off by; a held stream is logged at Debug, because the gate's holds are
  // counted per origin and a pinned origin is warned about once (#2667), not once per stream per run.
  private async Task<Outcome> _archivedAsync(Run run, Guid streamId, ArchiveWriteResult written, CancellationToken ct) {
    var held = string.Equals(written.Status, ArchiveStatus.AWAITING_SEAL, StringComparison.Ordinal);
    var heldTask = held ? "archive" : null;
    var refusals = 0;
    if (run.Services.GetService<IWorkCoordinator>() is { } coordinator) {
      refusals = await coordinator.RecordCutAwaitingSealAsync(streamId, heldTask, null, _timeProvider.GetUtcNow(), ct)
        .ConfigureAwait(false);
    }
    if (held) {
      var retryAt = run.HeldUntil(refusals);
      LogArchiveHeld(_logger, streamId, refusals, retryAt);
      return Outcome.PutOff(written.Status, refusals);
    }
    if (!written.Archived) {
      LogArchiveRefused(_logger, streamId, written.Status);
      return Outcome.PutOff(written.Status);
    }
    return new Outcome(StreamDispositionOutcome.ARCHIVED, written.EventsArchived);
  }

  // The events the purge removed from the event store, by its own report.
  private static async Task<long> _purgeAsync(IServiceProvider services, Guid streamId, DestructionReason reason, CancellationToken ct) {
    var report = await services.GetRequiredService<IStreamPurger>().PurgeAsync(new StreamPurgeRequest {
      StreamIds = [streamId],
      RequestedBy = STEP_NAME,
      Reason = _purgeReason(reason),
    }, ct).ConfigureAwait(false);
    return report.Totals.GetValueOrDefault("wh_event_store");
  }

  private static string _purgeReason(DestructionReason reason) => reason switch {
    DestructionReason.IdleTtlElapsed => "Nothing was appended to the stream for its type's IdleTtl, and its end-of-life action purges it",
    DestructionReason.MaxAgeReached => "The stream's first append is older than its type's MaxAge, and its end-of-life action purges it",
    DestructionReason.TenantByteCapExceeded => "The tenant's streams of the type exceed its TenantByteCap, and its end-of-life action purges it",
    _ => "The sealed stream's FinalizeGrace passed and its disposition purges it",
  };

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Closing the books of stream {StreamId} deferred until {RetryAt}: AwaitingReplay, it waits for the replay of appends it was restored for; the book-closing handler was not asked (#2808)")]
  static partial void LogBooksAwaitReplay(ILogger logger, Guid streamId, DateTimeOffset retryAt);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Run stream {StreamId} is past its type's end-of-life trigger but holds no closed claim, and its events say {State}; it stays and is asked again after {AskedAgainAt}")]
  static partial void LogRunNotEnded(ILogger logger, Guid streamId, UnclosedRunState state, DateTimeOffset askedAgainAt);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The streams that still wait for their end-of-life policy could not be counted; whizbang.maintenance.stream_disposition.waiting reports nothing until a later run counts them. What this run did stands")]
  static partial void LogBacklogNotCounted(ILogger logger, Exception exception);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Disposition of stream {StreamId} deferred until {RetryAt}: {Readiness}")]
  static partial void LogNotReady(ILogger logger, Guid streamId, StreamDispositionReadiness readiness, DateTimeOffset retryAt);

  [LoggerMessage(Level = LogLevel.Information, Message = "Disposition of stream {StreamId} deferred by the PreDestruction hook until {Until}")]
  static partial void LogVetoed(ILogger logger, Guid streamId, DateTimeOffset until);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Archiving stream {StreamId} was refused ({Status}); its disposition is deferred")]
  static partial void LogArchiveRefused(ILogger logger, Guid streamId, string status);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Archiving stream {StreamId} is held by the seal gate (awaiting_seal, refusal {Refusals} in a row); retried at {RetryAt}")]
  static partial void LogArchiveHeld(ILogger logger, Guid streamId, int refusals, DateTimeOffset retryAt);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Stream {StreamId} kept: its disposition is {Disposition}, which cannot run: {Reason}")]
  static partial void LogUnavailable(ILogger logger, Guid streamId, Disposition disposition, string reason);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Disposition of stream {StreamId} failed and is deferred")]
  static partial void LogDispositionThrew(ILogger logger, Guid streamId, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning, Message = "PostDestruction hook threw for stream {StreamId}; its disposition already ran")]
  static partial void LogPostHookThrew(ILogger logger, Guid streamId, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Stream {StreamId} is due to close its books, but no {Missing} is registered; deferred until {RetryAt}")]
  static partial void LogCannotCloseBooks(ILogger logger, Guid streamId, string missing, DateTimeOffset retryAt);

  [LoggerMessage(Level = LogLevel.Debug, Message = "The IBookClosingHandler is not ready to close the books of stream {StreamId}; deferred until {RetryAt}")]
  static partial void LogBooksNotPrepared(ILogger logger, Guid streamId, DateTimeOffset retryAt);

  [LoggerMessage(Level = LogLevel.Information, Message = "Closing the books of stream {StreamId}: {Status}, successor {SuccessorStreamId}")]
  static partial void LogBooksClosed(ILogger logger, Guid streamId, BookCloseStatus status, Guid? successorStreamId);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Stream {StreamId} picked by its {Trigger} trigger was appended to since; it is left open")]
  static partial void LogAppendedSincePicked(ILogger logger, Guid streamId, StreamEndOfLifeTrigger trigger);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Stream {StreamId} is over its version cap, but no IStreamPrefixTruncator is registered; deferred until {RetryAt}")]
  static partial void LogNoTruncator(ILogger logger, Guid streamId, DateTimeOffset retryAt);

  [LoggerMessage(Level = LogLevel.Information, Message = "Stream {StreamId} is over its version cap; the cut through {ThroughVersion} did not happen ({Status}) and is deferred until {RetryAt}")]
  static partial void LogPrefixNotCut(ILogger logger, Guid streamId, long throughVersion, string status, DateTimeOffset retryAt);
}
