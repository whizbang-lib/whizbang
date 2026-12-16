// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The applies this process has compared with today's code and defaults (#3028 addendum A.5, bounds row 13): each is
/// compared once per process, the first time a replay folds it, whichever scope's replay that is. Bounded by
/// <see cref="CollectiveDefaults.FingerprintCheckCapacity"/>: past it the memory starts again, so an apply is at most
/// compared, and reported, once more.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs:ARebuildOfManyRows_ComparesEachApplyOnceAsync</tests>
public sealed class CollectiveFingerprintChecks {
  private readonly ConcurrentDictionary<long, byte> _checked = new();
  private readonly int _capacity;

  /// <summary>Creates the memory, holding at most <paramref name="capacity"/> applies; zero holds none.</summary>
  /// <param name="capacity">The most applies remembered.</param>
  public CollectiveFingerprintChecks(int capacity) {
    ArgumentOutOfRangeException.ThrowIfNegative(capacity);
    _capacity = capacity;
  }

  /// <summary>Whether <paramref name="applyId"/> is still to be compared in this process; true once, then false.</summary>
  /// <param name="applyId">The apply.</param>
  /// <returns>True when the caller compares it now.</returns>
  public bool TryBegin(long applyId) {
    if (_capacity == 0) {
      return true;
    }
    if (_checked.Count >= _capacity) {
      _checked.Clear();
    }
    return _checked.TryAdd(applyId, 0);
  }
}
