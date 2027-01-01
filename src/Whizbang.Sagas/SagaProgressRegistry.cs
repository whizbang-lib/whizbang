// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Sagas;

/// <summary>
/// What happens to each saga's closed runs' progress, as every <c>[Saga]</c> declaration in the process declared it
/// (<c>Progress</c>), when it declared anything other than the default <see cref="SagaProgressDisposition.Delete"/>.
/// </summary>
/// <remarks>
/// Registered by the saga generator from a module initializer, as <see cref="SagaAbandonRegistry"/> is, and the first
/// registration stands. <c>SagaOptions.ProgressDispositionFor</c> is the one place the effective value is read:
/// configuration first, then this registry, then <see cref="SagaProgressDisposition.Delete"/>.
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaReclaimTests.cs:Registry_FirstDeclarationStands_AndAnUndeclaredSagaHasNoneAsync</tests>
public static class SagaProgressRegistry {
  private static readonly ConcurrentDictionary<string, SagaProgressDisposition> _bySaga = new(StringComparer.Ordinal);

  /// <summary>Registers a saga's declared disposition. A second registration of the same saga is ignored.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <param name="disposition">Its declared disposition.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static void Register(string sagaName, SagaProgressDisposition disposition) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    _bySaga.TryAdd(sagaName, disposition);
  }

  /// <summary>The saga's declared disposition, or <see langword="null"/> when it declared none.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static SagaProgressDisposition? For(string sagaName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return _bySaga.TryGetValue(sagaName, out var disposition) ? disposition : null;
  }
}
