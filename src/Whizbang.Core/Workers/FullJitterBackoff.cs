// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT
#pragma warning disable // RED stub

namespace Whizbang.Core.Workers;

/// <summary>
/// Exponential backoff with full jitter: each wait is drawn uniformly between zero (or a floor the failure asks for)
/// and a bound that doubles from <see cref="Initial"/> on every failure up to <see cref="Ceiling"/>.
/// </summary>
/// <remarks>
/// <para>
/// A fleet whose instances all fail at the same moment (a database restart, a server refusing connections) and all
/// back off by the same schedule retries in step: every instance comes back at the same instant, the server refuses
/// them all again, and the storm repeats on a fixed beat. Drawing each wait at random from the whole window spreads the
/// fleet's retries evenly across it, so the server sees a steady trickle it can accept instead of a wave it cannot.
/// </para>
/// <para>
/// A failure that says the server is refusing connections (too many connections, or not yet accepting them) asks for a
/// longer floor: the wait is then drawn between the floor and twice the floor, or the bound when that is larger, so it
/// is still spread rather than fixed at the floor.
/// </para>
/// <para>
/// The random draw is injectable, so a test fixes it and asserts exact waits. Not thread-safe: an owner shared by
/// several callers serializes access.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures#jittered-backoff</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FullJitterBackoffTests.cs</tests>
public sealed class FullJitterBackoff {
  private const int MAX_DOUBLINGS = 30;
  private readonly Func<double> _jitter;

  /// <summary>Creates the backoff.</summary>
  /// <param name="initial">The bound of the first wait.</param>
  /// <param name="ceiling">The largest bound a run of failures reaches.</param>
  /// <param name="jitter">
  /// Returns a value in [0, 1) for each wait; null draws from <see cref="Random.Shared"/>. A test passes a fixed value.
  /// </param>
  /// <exception cref="ArgumentOutOfRangeException">
  /// The initial bound is not positive, or the ceiling is below it.
  /// </exception>
  public FullJitterBackoff(TimeSpan initial, TimeSpan ceiling, Func<double>? jitter = null) {
    if (initial <= TimeSpan.Zero) {
      throw new ArgumentOutOfRangeException(nameof(initial), initial, "The initial bound must be positive.");
    }
    if (ceiling < initial) {
      throw new ArgumentOutOfRangeException(nameof(ceiling), ceiling, "The ceiling must be at least the initial bound.");
    }
    Initial = initial;
    Ceiling = ceiling;
    _jitter = jitter ?? _sharedJitter;
  }

  /// <summary>The bound of the first wait.</summary>
  public TimeSpan Initial { get; }

  /// <summary>The largest bound a run of failures reaches.</summary>
  public TimeSpan Ceiling { get; }

  /// <summary>How many waits the current run of failures has taken.</summary>
  public int Attempts { get; private set; }

  /// <summary>The bound the next wait is drawn under: <see cref="Initial"/> doubled per attempt, capped at the ceiling.</summary>
  public TimeSpan Bound {
    get {
      throw new NotImplementedException();
    }
  }

  /// <summary>Draws the wait before the next attempt, and grows the bound for the one after.</summary>
  /// <param name="floor">
  /// The shortest wait the failure asks for; <see cref="TimeSpan.Zero"/> (the default) asks for none. A positive floor
  /// draws between the floor and the larger of the bound and twice the floor.
  /// </param>
  /// <returns>The wait.</returns>
  public TimeSpan Next(TimeSpan floor = default) {
    throw new NotImplementedException();
  }

  /// <summary>Ends the run of failures: the next wait is drawn under <see cref="Initial"/> again.</summary>
  public void Reset() => throw new NotImplementedException();

  public static TimeSpan Draw(TimeSpan bound, TimeSpan floor, double fraction) => throw new NotImplementedException();

  public static double RandomDraw() => throw new NotImplementedException();

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2245:Using pseudorandom number generators (PRNGs) is security-sensitive",
    Justification = "The draw spreads retry timing across a fleet; predictability carries no security impact.")]
  private static double _sharedJitter() => Random.Shared.NextDouble();
}
