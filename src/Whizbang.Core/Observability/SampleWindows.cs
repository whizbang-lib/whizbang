// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Observability;

/// <summary>
/// The windows a fleet-wide reading is taken in (#2911): a fixed interval, shifted by a phase that is stable for one
/// database and different between databases, with each run started at a random point early in its window.
/// </summary>
/// <remarks>
/// <para>
/// Windows aligned to multiples of the interval start at the same wall-clock instant in every database, so on a server
/// shared by many databases every reading started together. The phase is a hash of the database's name, so every
/// instance of one service (one database) names the same windows and one of them claims each, while the databases on a
/// server spread across the interval. The jitter spreads the instances of one database inside their window, and is
/// bounded so a run never leaves the window it was scheduled for.
/// </para>
/// <para>
/// The window a run claims is the one it was scheduled into, never one read back from the clock when the timer fires:
/// a timer armed in whole milliseconds can fire a little early, and a window read back then would be the previous one.
/// </para>
/// </remarks>
/// <param name="Interval">The window length; greater than zero.</param>
/// <param name="PhaseTicks">Where windows start, past each multiple of the interval, in ticks.</param>
/// <param name="Jitter">The largest share of the interval a run starts after its window does; 0 to 0.5.</param>
/// <docs>operations/observability/metrics#when-the-readings-run</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/SampleWindowsTests.cs</tests>
internal readonly record struct SampleWindows(TimeSpan Interval, long PhaseTicks, double Jitter) {
  /// <summary>The most a run may start into its window, as a share of the interval, so it always runs inside it.</summary>
  internal const double MAX_JITTER = 0.5;

  /// <summary>The windows of <paramref name="interval"/> for the database named <paramref name="database"/>.</summary>
  internal static SampleWindows For(TimeSpan interval, string database, double jitter) =>
    new(interval, (long)(StableHash(database) % (ulong)interval.Ticks), Math.Clamp(jitter, 0, MAX_JITTER));

  /// <summary>The start, in UTC ticks, of the window holding <paramref name="at"/>.</summary>
  internal long WindowOf(DateTimeOffset at) {
    var sincePhase = at.UtcTicks - PhaseTicks;
    var into = ((sincePhase % Interval.Ticks) + Interval.Ticks) % Interval.Ticks;
    return at.UtcTicks - into;
  }

  /// <summary>
  /// The next run after <paramref name="now"/>: the window after the one holding it (and after <paramref name="after"/>,
  /// the window last run), and the wait until a point drawn by <paramref name="draw"/> (0 to 1) inside the jittered head
  /// of that window, in whole milliseconds rounded up.
  /// </summary>
  /// <remarks>
  /// A timer is armed in whole milliseconds, so a wait with a fraction of one fires up to a millisecond early, inside the
  /// window before the one it was armed for. The wait is rounded up, and the window is never one already run, so a timer
  /// that fires early cannot run the same window twice.
  /// </remarks>
  internal (long Window, TimeSpan Wait) Next(DateTimeOffset now, double draw, long after = long.MinValue) {
    var window = Math.Max(WindowOf(now), after) + Interval.Ticks;
    var runAt = window + (long)(Interval.Ticks * Jitter * Math.Clamp(draw, 0, 1));
    var milliseconds = (runAt - now.UtcTicks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
    return (window, TimeSpan.FromMilliseconds(milliseconds));
  }

  /// <summary>FNV-1a over the UTF-16 code units: stable across processes and runtimes, unlike string.GetHashCode.</summary>
  internal static ulong StableHash(string value) {
    var hash = 14695981039346656037UL;
    foreach (var c in value) {
      hash = (hash ^ c) * 1099511628211UL;
    }
    return hash;
  }
}
