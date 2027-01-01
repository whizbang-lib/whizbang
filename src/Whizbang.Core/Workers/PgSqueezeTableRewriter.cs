// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// The <see cref="TableRewriteStrategies.PG_SQUEEZE"/> strategy: rewrites a table online through pg_squeeze, which
/// copies it while it stays readable and writable and takes an exclusive lock only for the final swap, then re-measures
/// it.
/// </summary>
/// <remarks>
/// <para>
/// It is run by <see cref="OnlineTableRewriteStep"/> from the maintenance cycle, largest bloat first within
/// <see cref="MaintenanceWorkerOptions.OnlineRewriteMaxBytesPerCycle"/>, never by the boot-time <c>Rewrite</c> step.
/// Whether pg_squeeze is usable is the capability verdict's question (start fails without it when
/// <see cref="TableRewriteStrategy.PgSqueeze"/> is chosen) and the step's, which runs it only when pg_squeeze is Ready,
/// so <see cref="CanRun"/> is always true.
/// </para>
/// <para>
/// The rewrite itself is <see cref="IWorkCoordinator.SqueezeTableAsync"/>, which validates the table name, checks the
/// prerequisites pg_squeeze has (logical WAL, a free replication slot, an identity index, the role's rights) and
/// reports an unmet one instead of calling it. It also makes the table safe first when a column default PostgreSQL never
/// wrote into the older rows would leave blank index entries, and reads the indexes afterwards (#3442); the lock that
/// takes is waited for at most <see cref="MaintenanceWorkerOptions.SqueezeLockTimeout"/>.
/// </para>
/// </remarks>
/// <param name="options">The maintenance options: the lock timeouts; the defaults when null.</param>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <docs>operations/infrastructure/storage-maintenance#online-rewrite</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/OnlineTableRewriteStepTests.cs</tests>
public sealed class PgSqueezeTableRewriter(IOptions<MaintenanceWorkerOptions>? options) : ITableRewriter {
  /// <summary>The configuration key of the lock timeout, as logs and validation name it (#3442).</summary>
  internal const string LOCK_TIMEOUT_KEY = "Whizbang:Workers:Maintenance:SqueezeLockTimeout";

  private readonly MaintenanceWorkerOptions _settings = options?.Value ?? new MaintenanceWorkerOptions();

  /// <summary>Creates the strategy with the default lock timeouts.</summary>
  /// <docs>operations/infrastructure/storage-maintenance#online-rewrite</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PgSqueezeTableRewriterTests.cs:WithoutOptions_TheDefaultLockTimeoutsApplyAsync</tests>
  public PgSqueezeTableRewriter() : this(null) { }

  /// <inheritdoc />
  public string Strategy => TableRewriteStrategies.PG_SQUEEZE;

  /// <inheritdoc />
  public bool CanRun => true;

  /// <inheritdoc />
  public string CannotRunReason => "always runnable: pg_squeeze's readiness is the capability verdict's and the online rewrite step's to check";

  /// <inheritdoc />
  public Task<double?> RewriteAsync(IWorkCoordinator coordinator, string tableName, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(coordinator);
    return coordinator.SqueezeTableAsync(
      tableName, new SqueezeLockTimeouts(_settings.SqueezeLockTimeout, _settings.ReindexLockTimeout), cancellationToken);
  }

  /// <summary>
  /// Why <paramref name="lockTimeout"/> is not a usable <see cref="MaintenanceWorkerOptions.SqueezeLockTimeout"/>, or
  /// nothing: it must be positive, and fit the milliseconds <c>lock_timeout</c> takes (#3442).
  /// </summary>
  internal static List<string> ValidateLockTimeout(TimeSpan lockTimeout) =>
    lockTimeout > TimeSpan.Zero && lockTimeout.TotalMilliseconds <= int.MaxValue
      ? []
      : [$"{LOCK_TIMEOUT_KEY} must be positive and at most {int.MaxValue} milliseconds (was {lockTimeout:c}); zero would let the "
         + "lock wait, and every statement queued behind it, last as long as an open transaction does."];
}
