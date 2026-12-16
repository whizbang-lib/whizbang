// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Sagas;

/// <summary>
/// How long a run of each saga may go without an outcome before it is abandoned, as every <c>[Saga]</c> declaration in
/// the process declared it (<c>AbandonAfter</c>).
/// </summary>
/// <remarks>
/// <para>
/// The saga generator parses each declaration when the project builds and registers it from a module initializer, so
/// nothing is parsed at run time and nothing is registered by the host. Composed per assembly for the reason
/// <see cref="SagaOutcomeRegistry"/> is: a saga declared in a library is commonly hosted by a service the library knows
/// nothing about. A saga service written by hand without <c>[Saga]</c> declares its timeframe where it registers,
/// through <c>AddSagaService</c>, which is per host rather than here.
/// </para>
/// <para>
/// The first registration stands. A library and the host that composes it can both register the same saga, and a
/// second registration that changed the timeframe would give runs of one saga different deadlines.
/// <c>SagaOptions.AbandonAfterFor</c> is the one place the effective value is read: configuration first, then the
/// host's declarations, then this registry.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Registry_FirstDeclarationStands_AndRefusesANonPositiveTimeframeAsync</tests>
public static class SagaAbandonRegistry {
  private static readonly ConcurrentDictionary<string, TimeSpan> _bySaga = new(StringComparer.Ordinal);

  /// <summary>Records how long a run of the saga may take. Called from generated registration; idempotent.</summary>
  /// <param name="sagaName">The saga's name, as passed to its <c>[Saga("Name")]</c>.</param>
  /// <param name="abandonAfter">How long a run may go without an outcome. Greater than zero.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="abandonAfter"/> is zero or negative.</exception>
  public static void Register(string sagaName, TimeSpan abandonAfter) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(abandonAfter, TimeSpan.Zero);
    _bySaga.TryAdd(sagaName, abandonAfter);
  }

  /// <summary>The saga's declared timeframe, or <see langword="null"/> when no declaration registered one.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <returns>The declared timeframe, or <see langword="null"/>.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static TimeSpan? For(string sagaName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return _bySaga.TryGetValue(sagaName, out var abandonAfter) ? abandonAfter : null;
  }

  /// <summary>Every saga name a declaration registered (#3077).</summary>
  internal static IEnumerable<string> Names => _bySaga.Keys;
}
