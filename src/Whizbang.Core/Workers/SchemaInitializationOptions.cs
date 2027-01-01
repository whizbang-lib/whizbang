// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// Options controlling how the schema initializer runs at startup. The initializer applies
/// migrations and then signals <see cref="ISchemaReadyGate"/> so gated workers can proceed.
/// </summary>
/// <docs>fundamentals/work-coordinator/startup-ordering</docs>
public sealed class SchemaInitializationOptions {
  /// <summary>
  /// When <see langword="true"/> (<b>the default — turnkey</b>), initialization runs <b>in the
  /// background</b>: <c>StartAsync</c> returns immediately so the host binds and can answer a liveness
  /// probe, while <see cref="ISchemaReadyGate"/> stays closed until migrations succeed. Staged workers
  /// (the host starts each only at its registered start point) and the managed readiness health
  /// that reports "migrating" as ready hold off until then, so
  /// nothing touches an unmigrated schema and the pod is not rolled back for a long migration. On
  /// failure the gate never opens (fail-closed).
  /// <para>
  /// Opt out by setting <see langword="false"/>: schema initialization then runs <b>inline in the
  /// host's <c>StartAsync</c></b> — the host does not finish starting (no HTTP port bound, no workers)
  /// until migrations complete, and a migration failure aborts startup. Choose this only if code after
  /// <c>host.Run()</c> must assume a fully-migrated schema the instant the host starts.
  /// </para>
  /// </summary>
  public bool NonBlockingSchemaInit { get; set; } = true;

  /// <summary>
  /// Optional hard ceiling for a single initialization attempt. Only meaningful with
  /// <see cref="NonBlockingSchemaInit"/> = <see langword="true"/>: once <c>StartAsync</c> has
  /// returned and liveness is green, a hung migration (a deadlock or an indefinite lock wait)
  /// would otherwise never be caught. When set and exceeded, initialization is treated as failed
  /// (the gate stays closed) — so the pod never becomes ready and the rollout fails cleanly rather
  /// than sitting alive-but-wedged forever. <see langword="null"/> (the default) = no timeout.
  /// </summary>
  public TimeSpan? MigrationTimeout { get; set; }

  /// <summary>
  /// Delay between background initialization attempts when
  /// <see cref="NonBlockingSchemaInit"/> is enabled and an attempt fails (including a
  /// <see cref="MigrationTimeout"/>). The loop is fail-closed WHILE retrying — the schema-ready
  /// gate stays shut, so nothing touches an unmigrated schema — but it never gives up: a
  /// transient environment problem (connection exhaustion, a broken pool) recovers, and a pod
  /// that never re-attempts is a not-ready zombie only a human can fix. Default 30 seconds.
  /// </summary>
  /// <docs>data/turnkey-initialization</docs>
  public TimeSpan InitRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// The largest bound a run of failed initialization attempts reaches (#2915). Each retry waits a full-jitter draw
  /// under a bound that doubles from <see cref="InitRetryDelay"/> up to this, at least the refusal floor for a refused
  /// connection, so a fleet that failed together does not retry together. A value below <see cref="InitRetryDelay"/>
  /// is refused by the validator. Default five minutes. Bound from <c>Whizbang:SchemaInitialization:InitRetryMaxDelay</c>.
  /// </summary>
  /// <docs>data/turnkey-initialization</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Schema/SchemaInitializationRetryBackoffTests.cs</tests>
  public TimeSpan InitRetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>
  /// How long a dispatch made before the migration completes waits for it (#1877). A send, publish or local
  /// invoke that arrives while <see cref="ISchemaReadyGate"/> is closed is deferred until the gate opens, then
  /// runs; the caller's cancellation token still applies. When the wait exceeds this limit the dispatch fails
  /// with <see cref="WhizbangNotReadyException"/>, so a migration that never completes does not hang requests
  /// forever. Default five minutes. <see cref="TimeSpan.Zero"/> refuses at once, as dispatch did before
  /// deferral; <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> waits without a limit. Bound from
  /// <c>Whizbang:SchemaInitialization:DispatchMaxWait</c>.
  /// </summary>
  /// <remarks>
  /// To keep the application from serving anything until the migration completes, set
  /// <see cref="NonBlockingSchemaInit"/> to <see langword="false"/> instead; that hold stays opt-in.
  /// </remarks>
  /// <docs>operations/workers/database-readiness</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherSchemaGateTests.cs:DeferredDispatch_ByDefault_WaitsAtMostFiveMinutesThenThrowsNotReadyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherSchemaGateTests.cs:DeferredDispatch_WithAConfiguredMaxWait_ThrowsNotReadyWhenThatWaitElapsesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherSchemaGateTests.cs:DeferredDispatch_WithAZeroMaxWait_RefusesAtOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherSchemaGateTests.cs:HoldingTheApplicationUntilMigrated_StaysOptInAsync</tests>
  public TimeSpan DispatchMaxWait { get; set; } = DefaultDispatchMaxWait;

  /// <summary>The default of <see cref="DispatchMaxWait"/>: five minutes.</summary>
  /// <docs>operations/workers/database-readiness</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherSchemaGateTests.cs:DeferredDispatch_ByDefault_WaitsAtMostFiveMinutesThenThrowsNotReadyAsync</tests>
  internal static readonly TimeSpan DefaultDispatchMaxWait = TimeSpan.FromMinutes(5);
}
