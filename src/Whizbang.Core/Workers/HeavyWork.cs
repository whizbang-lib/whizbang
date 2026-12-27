// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// Admits heavy maintenance and integrity work across the whole database server, not just this process or this
/// database (#2913).
/// </summary>
/// <remarks>
/// <para>
/// Table rewrites, history re-walks, audit walks and reap scans were gated per process or per database. On a server
/// shared by many databases every maintainer ran them at once, and the statements competed for the same CPU and memory.
/// An admission names the work in the server's activity view and admits it only while few enough heavy statements, and
/// few enough connections, are already running there. Refused work waits a jittered delay and asks again, up to a
/// bound, and is otherwise deferred to its next cycle.
/// </para>
/// <para>
/// Work declares itself heavy rather than calling this: a maintenance step implements <see cref="IHeavyMaintenanceStep"/>
/// and the maintenance pipeline admits it. The PostgreSQL drivers register the admission; a host without one runs heavy
/// work unadmitted, as before.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HeavyMaintenanceStepTests.cs</tests>
public interface IHeavyWorkAdmission {
  /// <summary>
  /// Asks to run one piece of heavy work of <paramref name="kind"/>; waits, with jitter, while the server is busy, up to
  /// <see cref="HeavyWorkOptions.MaxWait"/>.
  /// </summary>
  /// <param name="kind">What the work is, short and stable (<c>table-rewrite</c>); it names the work on the server.</param>
  /// <param name="cancellationToken">Stops the wait.</param>
  /// <returns>A lease to dispose when the work is done; null when the work is deferred.</returns>
  Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default);
}

/// <summary>
/// A lease of <see cref="IHeavyWorkAdmission"/> that opened a connection of its own to hold its slot, and lends it to the
/// work it admitted (#3349): work that runs on it takes one connection of the service's pool instead of two.
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeavyWorkAdmissionTests.cs:ALease_LendsTheConnectionItOpened_AndNeverALaneSlotsAsync</tests>
public interface IHeavyWorkLease : IAsyncDisposable {
  /// <summary>The open connection the lease owns, valid until the lease is disposed; null when it opened none.</summary>
  System.Data.Common.DbConnection? Connection { get; }
}

/// <summary>
/// A maintenance step whose work is heavy: the maintenance pipeline admits it through <see cref="IHeavyWorkAdmission"/>
/// before it runs, and skips it for the pass when the server is too busy (#2913).
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HeavyMaintenanceStepTests.cs</tests>
public interface IHeavyMaintenanceStep : IMaintenanceStep {
  /// <summary>What the work is, short and stable (<c>table-rewrite</c>); it names the work on the server.</summary>
  string HeavyWorkKind { get; }
}

/// <summary>
/// The server-wide admission of heavy work (#2913), bound from <c>Whizbang:HeavyWork</c>.
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HeavyWorkOptionsTests.cs</tests>
public sealed class HeavyWorkOptions {
  /// <summary>The configuration section the options bind from.</summary>
  public const string SECTION = "Whizbang:HeavyWork";

  /// <summary>
  /// Whether heavy work waits for admission. Default <c>true</c>; <c>false</c> runs it at once, as before #2913.
  /// </summary>
  /// <remarks>Configuration key <c>Whizbang:HeavyWork:Enabled</c>.</remarks>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// The most pieces of heavy work running at once on the database server, across every database and service on it.
  /// Default 3; at least 1.
  /// </summary>
  /// <remarks>Configuration key <c>Whizbang:HeavyWork:MaxConcurrent</c>.</remarks>
  public int MaxConcurrent { get; set; } = 3;

  /// <summary>
  /// The share of the server's <c>max_connections</c> its backends may already use for heavy work to be admitted.
  /// Default 0.8; greater than 0 and at most 1.
  /// </summary>
  /// <remarks>Configuration key <c>Whizbang:HeavyWork:MaxBackendShare</c>.</remarks>
  public double MaxBackendShare { get; set; } = 0.8;

  /// <summary>
  /// How long refused work waits before asking again, on average; each wait is drawn from half to one and a half times
  /// this. Default 15 seconds; greater than zero.
  /// </summary>
  /// <remarks>Configuration key <c>Whizbang:HeavyWork:RetryDelay</c>.</remarks>
  public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(15);

  /// <summary>
  /// How long refused work keeps asking before it is deferred to its next cycle. Default one minute; zero asks once.
  /// </summary>
  /// <remarks>Configuration key <c>Whizbang:HeavyWork:MaxWait</c>.</remarks>
  public TimeSpan MaxWait { get; set; } = TimeSpan.FromMinutes(1);

  /// <summary>
  /// After a start, how many maintenance passes heavy steps are put off, at most, drawn at random per start (#2914): a
  /// restart or an upgrade of a whole fleet otherwise ran every database's catch-up work (a rewrite, a re-walk a
  /// migration sent back to the start) in its first pass, together. Default 3: a heavy step first runs on pass 2, 3 or
  /// 4. 0 runs heavy steps from the first pass. At least 0.
  /// </summary>
  /// <remarks>Configuration key <c>Whizbang:HeavyWork:StartupDeferralPasses</c>.</remarks>
  /// <docs>operations/infrastructure/storage-maintenance#heavy-work-after-a-start</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HeavyStepStartupDeferralTests.cs</tests>
  public int StartupDeferralPasses { get; set; } = 3;
}
