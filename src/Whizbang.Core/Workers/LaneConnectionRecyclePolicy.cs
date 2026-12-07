// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// When a connection lane's slot closes its database connection and opens a fresh one: after heavy work, and once the
/// connection reaches its lifetime cap.
/// </summary>
/// <remarks>
/// <para>
/// A PostgreSQL backend keeps every PL/pgSQL function it compiled and every statement plan it cached until the backend
/// exits; <c>DISCARD PLANS</c> and <c>DISCARD ALL</c> free none of that memory (measured: 0 MB of a 12.7 MB maintenance
/// backend). A backend that ran one maintenance pass and one integrity sweep holds about 12.7 MB, and holds it for as
/// long as the connection stays open, so the only way to give it back is to end the backend: close the connection.
/// </para>
/// <para>
/// A slot that runs heavy work (the maintenance pass, an integrity sweep) recycles after each heavy cycle, which costs
/// one connect per cycle. A light slot (a loop that runs every minute, such as a checkpoint publish or a delivery drain)
/// passes <c>heavyCycleEnded: false</c>, so it does not reconnect each time it runs, and recycles only at the lifetime
/// cap, unless it just ran heavy work. The lifetime cap also bounds what a slot gathers from the long tail of rare
/// statements.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/backend-memory#recycling-a-lane-connection</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/LaneConnectionRecyclePolicyTests.cs</tests>
public sealed class LaneConnectionRecyclePolicy {
  /// <summary>Creates the policy from its settings.</summary>
  /// <param name="settings">When to recycle.</param>
  public LaneConnectionRecyclePolicy(LaneConnectionRecycleSettings settings) {
    ArgumentNullException.ThrowIfNull(settings);
    Settings = settings;
  }

  /// <summary>The settings the policy decides by.</summary>
  public LaneConnectionRecycleSettings Settings { get; }

  /// <summary>Whether the slot's connection should be closed now, at the end of a cycle.</summary>
  /// <param name="connectionAge">How long the connection has been open.</param>
  /// <param name="heavyCycleEnded">True when the cycle that just ended ran heavy work.</param>
  /// <returns>True to close the connection, so the backend and everything it cached are freed.</returns>
  public bool ShouldRecycle(TimeSpan connectionAge, bool heavyCycleEnded) =>
    (heavyCycleEnded && Settings.RecycleAfterHeavyCycle)
    || (Settings.MaxLifetime > TimeSpan.Zero && connectionAge >= Settings.MaxLifetime);
}

/// <summary>
/// The two settings a lane slot's recycling is decided by. The maintenance lane's options carry them (configuration
/// keys <c>RecycleAfterHeavyCycle</c> and <c>MaxLifetimeSeconds</c> in the lane's section) and build this value.
/// </summary>
/// <param name="RecycleAfterHeavyCycle">Close the connection after every heavy cycle. Default true.</param>
/// <param name="MaxLifetime">The longest a connection stays open; <see cref="TimeSpan.Zero"/> for no cap. Default 10 minutes.</param>
/// <docs>operations/infrastructure/backend-memory#recycling-a-lane-connection</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/LaneConnectionRecyclePolicyTests.cs</tests>
public sealed record LaneConnectionRecycleSettings(bool RecycleAfterHeavyCycle, TimeSpan MaxLifetime) {
  /// <summary>The configuration key of the lifetime cap, in seconds.</summary>
  public const string MAX_LIFETIME_SECONDS_KEY = "MaxLifetimeSeconds";

  /// <summary>The configuration key of the switch that recycles after every heavy cycle.</summary>
  public const string RECYCLE_AFTER_HEAVY_CYCLE_KEY = "RecycleAfterHeavyCycle";

  /// <summary>The default lifetime cap, in seconds.</summary>
  public const int DEFAULT_MAX_LIFETIME_SECONDS = 600;

  /// <summary>Recycle after every heavy cycle, and at most every 10 minutes.</summary>
  public static LaneConnectionRecycleSettings Default { get; } =
    new(RecycleAfterHeavyCycle: true, MaxLifetime: TimeSpan.FromSeconds(DEFAULT_MAX_LIFETIME_SECONDS));

  /// <summary>The settings from their configuration values.</summary>
  /// <param name="recycleAfterHeavyCycle">The <c>RecycleAfterHeavyCycle</c> value.</param>
  /// <param name="maxLifetimeSeconds">The <c>MaxLifetimeSeconds</c> value; 0 for no cap.</param>
  /// <returns>The settings.</returns>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLifetimeSeconds"/> is negative.</exception>
  public static LaneConnectionRecycleSettings From(bool recycleAfterHeavyCycle, int maxLifetimeSeconds) {
    ArgumentOutOfRangeException.ThrowIfNegative(maxLifetimeSeconds);
    return new(recycleAfterHeavyCycle, TimeSpan.FromSeconds(maxLifetimeSeconds));
  }

  /// <summary>
  /// The failures of the configuration values, naming the key under <paramref name="section"/>: a negative lifetime.
  /// For the lane options' validator, so a bad value stops the host at start instead of reaching the lane.
  /// </summary>
  /// <param name="maxLifetimeSeconds">The <c>MaxLifetimeSeconds</c> value.</param>
  /// <param name="section">The configuration section the keys are under.</param>
  /// <returns>One message per invalid key; empty when the values are valid.</returns>
  public static IReadOnlyList<string> Validate(int maxLifetimeSeconds, string section) =>
    maxLifetimeSeconds < 0
      ? [$"{section}:{MAX_LIFETIME_SECONDS_KEY} must be 0 (no cap) or more seconds; it is {maxLifetimeSeconds}."]
      : [];
}
