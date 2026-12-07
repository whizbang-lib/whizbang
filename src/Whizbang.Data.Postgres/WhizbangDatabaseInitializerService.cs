// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Hosted service that initializes the Whizbang database schema, then signals
/// <see cref="ISchemaReadyGate"/> so workers (which await the gate at the top of their ExecuteAsync)
/// can issue SQL. One for every driver: each driver registers an <see cref="ISchemaInitializationRunner"/>
/// for what it initializes, and this service runs every one of them, in registration order, before it opens
/// the gate.
/// </summary>
/// <remarks>
/// <para>
/// <b>Non-blocking (default, <see cref="SchemaInitializationOptions.NonBlockingSchemaInit"/> = true):</b>
/// initialization runs in the background and <c>StartAsync</c> returns immediately, so the host
/// binds its port and begins serving <em>while migrations are still running</em>. That is the most
/// consequential fact about startup here, and it is why the availability gate and the readiness
/// check exist: the gate stays closed until migrations succeed, so nothing reaches an unmigrated
/// schema through them.
/// </para>
/// <para>
/// <b>Blocking (opt in with <c>NonBlockingSchemaInit = false</c>):</b>
/// migrations run inline in <c>StartAsync</c>, so the host does not finish starting (no HTTP port,
/// no workers) until they complete. A failure ends the process through the one exit path (#2126): a
/// startup failure (exit code 4), or an incompatible schema (exit code 5) when the schema is newer than
/// the binary, with the schema-ready gate still closed. A host without the exit path fails its start.
/// </para>
/// <para>
/// <b>In the non-blocking default:</b> initialization runs in the background; <c>StartAsync</c> returns
/// immediately so the host binds and can answer a liveness probe, while the gate stays closed until
/// migrations succeed. Workers — and a readiness check that reads the gate — hold off until then, so
/// nothing touches an unmigrated schema. On failure (including a
/// <see cref="SchemaInitializationOptions.MigrationTimeout"/>) the gate never opens (fail-closed):
/// the pod is alive but never ready, so it stays out of traffic rotation and the rollout fails
/// cleanly rather than being killed mid-migration by a startup probe.
/// </para>
/// <para>
/// Partition recompute is best-effort: a failure does NOT block <see cref="ISchemaReadyGate.MarkReady"/>.
/// It self-heals partition_number columns left inconsistent by a previous PartitionCount (e.g.,
/// crossing a partition-count boundary on redeploy).
/// </para>
/// </remarks>
/// <docs>data/turnkey-initialization</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Schema/SchemaInitializationRunnersTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangDatabaseInitializerServiceTests.cs</tests>
internal sealed partial class WhizbangDatabaseInitializerService(
    IServiceProvider serviceProvider,
    IEnumerable<ISchemaInitializationRunner> runners,
    ISchemaReadyGate schemaReadyGate,
    IOptions<ClaimWorkerOptions> claimWorkerOptions,
    IOptions<SchemaInitializationOptions> schemaInitOptions,
    TimeProvider timeProvider,
    ILogger<WhizbangDatabaseInitializerService> logger,
    IEnumerable<ISchemaInitializationObserver> observers) : IHostedService, IDisposable {

  private readonly ISchemaInitializationObserver[] _observers = [.. observers];

  private readonly IServiceProvider _serviceProvider = serviceProvider;
  // Materialized once: the registration order is the run order, and a lazily enumerated sequence would be
  // re-enumerated on every attempt of the retry loop.
  private readonly ISchemaInitializationRunner[] _runners = [.. runners];
  private readonly ISchemaReadyGate _schemaReadyGate = schemaReadyGate;
  private readonly IOptions<ClaimWorkerOptions> _claimWorkerOptions = claimWorkerOptions;
  private readonly IOptions<SchemaInitializationOptions> _schemaInitOptions = schemaInitOptions;
  private readonly TimeProvider _timeProvider = timeProvider;
  private readonly ILogger<WhizbangDatabaseInitializerService> _logger = logger;

  private Task? _backgroundInit;
  private Task? _standDown;
  // The token is read once, with the source, while the source is alive: the retry loop waits on it after an attempt
  // fails, which can be after the host has disposed this service, and reading Token from a disposed source throws an
  // exception nothing awaits (it surfaced as an unobserved task exception).
  private readonly (CancellationTokenSource Source, CancellationToken Token) _stop = _newStop();
  private bool _disposed;

#pragma warning disable // RED stub
  internal Func<double>? RetryJitter { get; init; }
  internal Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
#pragma warning restore

  private static (CancellationTokenSource Source, CancellationToken Token) _newStop() {
    var source = new CancellationTokenSource();
    return (source, source.Token);
  }

  /// <summary>
  /// The background initialization task when <see cref="SchemaInitializationOptions.NonBlockingSchemaInit"/>
  /// is enabled; <see langword="null"/> otherwise. Test seam: await this to deterministically observe
  /// background init completion (success or fail-closed) without polling.
  /// </summary>
  internal Task? BackgroundInitTask => _backgroundInit;

  /// <summary>
  /// The stood-down instance keeping its row alive (#1992) when the <c>Assess</c> verdict was a stand-down;
  /// <see langword="null"/> otherwise. Ends when the host stops. Test seam: await it after <see cref="StopAsync"/>.
  /// </summary>
  internal Task? StandDownTask => _standDown;

  public Task StartAsync(CancellationToken cancellationToken) {
    if (_schemaInitOptions.Value.NonBlockingSchemaInit) {
      // Non-blocking: return now so the host binds and answers liveness; migrate in the background.
      // CancellationToken.None (not the startup token, which completes once StartAsync returns) —
      // MigrationTimeout is the migration's ceiling instead.
      _backgroundInit = Task.Run(_runInitializationLoggedAsync, CancellationToken.None);
      return Task.CompletedTask;
    }

    // Blocking: the host waits for init; a failure ends the process through the one exit path (#2126).
    return _runBlockingAsync(cancellationToken);
  }

  /// <summary>
  /// Blocking initialization (#2126): a failure is an exit, not an exception out of host start. An exception thrown out
  /// of <c>StartAsync</c> ends the process as an unhandled crash, whose exit code and log say nothing of why; instead the
  /// instance exits through the one exit path, as a <see cref="Whizbang.Core.RunControl.ExitCause.SchemaIncompatible"/>
  /// (code 5) when the schema is newer than this binary and a <see cref="Whizbang.Core.RunControl.ExitCause.StartupFailure"/>
  /// (code 4) otherwise. The schema-ready gate stays closed, so nothing touches the unmigrated schema while the host stops.
  /// A host without the exit path fails its start as before.
  /// </summary>
  private async Task _runBlockingAsync(CancellationToken cancellationToken) {
    try {
      await _runInitializationAsync(cancellationToken);
    } catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
      if (_serviceProvider.GetService<Whizbang.Core.RunControl.IWhizbangInstanceExit>() is not { } exit) {
        throw;
      }
      exit.RequestExit(StartupFailureOf(ex));
    }
  }

  /// <summary>The exit a blocking initialization failure takes: an incompatible schema, or a startup failure.</summary>
  /// <param name="failure">Why initialization failed.</param>
  /// <returns>The exit request.</returns>
  internal static Whizbang.Core.RunControl.InstanceExitRequest StartupFailureOf(Exception failure) =>
    failure is SchemaStandDownException
      ? new(Whizbang.Core.RunControl.ExitCause.SchemaIncompatible,
        "schema initialization found the schema newer than this binary, so this binary cannot run against it: " + failure.Message,
        failure)
      : new(Whizbang.Core.RunControl.ExitCause.StartupFailure,
        "schema initialization failed, and with NonBlockingSchemaInit = false the host does not start without it: " + failure.Message,
        failure);

  public Task StopAsync(CancellationToken cancellationToken) {
    // Ends the background retry loop (it waits on this token between attempts).
    _stop.Source.Cancel();
    return Task.CompletedTask;
  }

  /// <summary>Ends the background retry loop, if it is still running, and releases its token source.</summary>
  /// <remarks>
  /// Canceled before it is disposed, so a loop whose attempt fails after this returns sees a canceled token and ends,
  /// rather than retrying on a token that can no longer be canceled.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangDatabaseInitializerServiceCoverageTests.cs:BackgroundInit_AnAttemptFailingAfterDispose_EndsTheLoopWithoutFaultingAsync</tests>
  public void Dispose() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _stop.Source.Cancel();
    _stop.Source.Dispose();
  }

  private async Task _runInitializationLoggedAsync() {
    // Self-healing loop: fail-closed WHILE retrying, but never give up. MarkReady is only reached
    // on success, so the gate stays shut across failed attempts and no worker or readiness check
    // ever sees a ready schema; the host stays alive (liveness green) and re-attempts on a cadence
    // — a transient environment problem (connection exhaustion, a broken pool) recovers, and a pod
    // that never re-attempts is a not-ready zombie only a human can fix. The lifecycle is
    // deliberately NOT faulted here: FaultAsync drives Faulted -> Halted with no recovery API, so
    // faulting on a transient failure would permanently halt a pipeline whose next attempt
    // succeeds — the closed gate is the honest health signal while init re-attempts.
    var attempt = 0;
    while (true) {
      try {
        await _runInitializationAsync(CancellationToken.None);
        if (attempt > 0) {
          LogBackgroundInitializationRecovered(_logger, attempt + 1);
        }
        return;
      } catch (Exception ex) {
        attempt++;
        var delay = _schemaInitOptions.Value.InitRetryDelay;
        LogBackgroundInitializationRetrying(_logger, ex, attempt, delay.TotalSeconds);
        try {
          foreach (var observer in _observers) {
            await observer.OnAttemptFailedAsync(attempt, ex, _stop.Token).ConfigureAwait(false);
          }
          await (Delay is { } seam ? seam(delay, _stop.Token) : Task.Delay(delay, _timeProvider, _stop.Token)).ConfigureAwait(false);
        } catch (OperationCanceledException) {
          return;   // host shutdown ends the loop; the gate stays closed.
        }
      }
    }
  }

  private async Task _runInitializationAsync(CancellationToken cancellationToken) {
    // #1992: Assess is the first stage. The one verdict is produced before anything is applied, and every runner reads
    // that same verdict as its input. An unreadable version record throws here, before any runner, and fails the attempt.
    var assessment = await _assessAsync(cancellationToken);
    if (assessment is { StandsDownWithoutMigrating: true }) {
      await _standDownAsync(assessment, cancellationToken);
      return;
    }

    await _runMigrationsAsync(cancellationToken);

    // #2553: W! first. The application's schema stood down: the runners applied the W! migrations alone, and the
    // instance now stands down, since it serves only when both sides can.
    if (assessment is { Verdict: Whizbang.Core.Startup.StartupVerdict.StandDown }) {
      await _standDownAsync(assessment, cancellationToken);
      return;
    }

    // #1636: every driver's schema is in place; what follows is coordinated across the fleet and ends with the gate.
    await SchemaInitializationStages.CoordinatingAsync(_serviceProvider, cancellationToken);

    // Best-effort: recompute partition_number columns that may have drifted across a PartitionCount
    // change. NEVER blocks MarkReady — workers can run on a stale partition map (next claim cycle
    // picks them up correctly via the live PartitionCount).
    await TryRecomputePartitionsAsync(cancellationToken);

    _schemaReadyGate.MarkReady();
  }

  /// <summary>The verdict, or <see langword="null"/> when no driver supplied an assessor (startup runs as it always has).</summary>
  private async Task<Whizbang.Core.Startup.StartupAssessment?> _assessAsync(CancellationToken cancellationToken) =>
    _serviceProvider.GetService<Whizbang.Core.Startup.StartupAssessmentSource>() is { IsConfigured: true } source
      ? await source.AssessAsync(cancellationToken)
      : null;

  /// <summary>
  /// The schema is newer than this binary: nothing is applied and the schema-ready gate stays closed, which holds the
  /// data plane and keeps readiness failing while the process stays alive. The instance records why and registers at
  /// once, and stays registered until the host stops.
  /// </summary>
  private async Task _standDownAsync(Whizbang.Core.Startup.StartupAssessment assessment, CancellationToken cancellationToken) {
    if (Whizbang.Core.Startup.StartupStandDown.FromServices(_serviceProvider) is not { } standDown) {
      LogStoodDownUnregistered(_logger, assessment.Reason);
      return;
    }
    await standDown.RecordAsync(assessment, cancellationToken);
    _standDown = standDown.KeepVisibleAsync(_stop.Token);
  }

  private async Task _runMigrationsAsync(CancellationToken cancellationToken) {
    if (_schemaInitOptions.Value.MigrationTimeout is not { } ceiling) {
      await _runAllAsync(cancellationToken);
      return;
    }

    // TimeProvider-driven so the timeout is deterministically testable (FakeTimeProvider.Advance).
    using var timeoutCts = new CancellationTokenSource(ceiling, _timeProvider);
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
    try {
      await _runAllAsync(linkedCts.Token);
    } catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
      // The migration blew past its configured ceiling (not host shutdown). Surface it as a failure
      // so the gate never opens — the pod stays out of rotation and the rollout fails cleanly.
      throw new TimeoutException($"Schema initialization exceeded the configured MigrationTimeout of {ceiling}.");
    }
  }

  private async Task _runAllAsync(CancellationToken cancellationToken) {
    foreach (var runner in _runners) {
      await runner.RunAsync(cancellationToken);
    }
  }

  // internal (not private) so tests can exercise the best-effort/cancellation contract directly
  // without driving the static DbContextInitializationRegistry that initialization runs first.
  internal async Task TryRecomputePartitionsAsync(CancellationToken cancellationToken) {
    try {
      await using var scope = _serviceProvider.CreateAsyncScope();
      var coordinator = scope.ServiceProvider.GetService<IWorkCoordinator>();
      if (coordinator is null) {
        // No coordinator registered (e.g., test fixture without a driver) — nothing to do.
        return;
      }
      var partitionCount = _claimWorkerOptions.Value.PartitionCount;
      var result = await coordinator.RecomputePartitionNumbersAsync(partitionCount, cancellationToken);
      if (result.AnyRecomputed) {
        LogPartitionRecompute(_logger, partitionCount,
          result.InboxRowsRecomputed, result.OutboxRowsRecomputed, result.ActiveStreamsRowsRecomputed);
      }
    } catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) {
      // Query-level cancellation (e.g. a command timeout under startup load) — NOT host shutdown.
      // Recompute is best-effort and self-heals on the next claim cycle, so swallowing it honors the
      // documented "never blocks MarkReady" contract instead of letting the OCE escape and abort. A
      // genuine host-shutdown cancellation (the token IS canceled) still propagates.
      LogPartitionRecomputeFailed(_logger, ex);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogPartitionRecomputeFailed(_logger, ex);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Partition recompute on startup: PartitionCount={PartitionCount}, inbox={Inbox}, outbox={Outbox}, activeStreams={ActiveStreams}")]
  static partial void LogPartitionRecompute(
    ILogger logger, int partitionCount, long inbox, long outbox, long activeStreams);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Partition recompute on startup failed; continuing without it (non-fatal)")]
  static partial void LogPartitionRecomputeFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 3, Level = LogLevel.Error,
    Message = "Background schema initialization attempt {Attempt} failed; the schema-ready gate stays closed and the next attempt runs in {DelaySeconds}s")]
  static partial void LogBackgroundInitializationRetrying(ILogger logger, Exception ex, int attempt, double delaySeconds);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Standing down without an instance identity to register as: {Reason}. Nothing is applied and the schema-ready gate stays closed; the fleet cannot see this instance")]
  static partial void LogStoodDownUnregistered(ILogger logger, string reason);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Background schema initialization recovered on attempt {Attempt}; the schema-ready gate is now open")]
  static partial void LogBackgroundInitializationRecovered(ILogger logger, int attempt);
}
