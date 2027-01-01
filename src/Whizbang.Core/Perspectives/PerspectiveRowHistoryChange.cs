// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The replay write of a row whose history may have moved back below the position the row records (#3028 I3): a removal
/// that stepped the row's cursor back (a retired type's purge, or the superseding reaper stepping back to the newer copy)
/// flagged the rewind and recorded where the history changed. The replay's frontier is then below the row's recorded
/// position, which the ordering guard would refuse. A store that reads this lets that one write lower the row's recorded
/// position, in the write's own statement, to a frontier at or above the change point its cursor records while the flag
/// is set; every other write keeps the ordering guard as it is.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowHistoryChangeTests.cs</tests>
public static class PerspectiveRowHistoryChange {
  private static readonly AsyncLocal<(Guid RowId, string PerspectiveName)?> _current = new();

  /// <summary>The perspective whose cursor this flow's write of <paramref name="rowId"/> consults, or null.</summary>
  /// <param name="rowId">The row written.</param>
  /// <returns>The perspective's name, or null for a write that keeps the ordering guard as it is.</returns>
  public static string? For(Guid rowId) =>
    _current.Value is { } current && current.RowId == rowId ? current.PerspectiveName : null;

  /// <summary>
  /// Lets this flow's replay write of <paramref name="rowId"/> consult <paramref name="perspectiveName"/>'s cursor until
  /// the handle is disposed. Synchronous on purpose, as <see cref="PerspectiveRowLife.Begin"/> is.
  /// </summary>
  /// <param name="rowId">The row written.</param>
  /// <param name="perspectiveName">The perspective whose cursor records the change point.</param>
  /// <returns>A handle that restores what this flow carried before.</returns>
  public static IDisposable Begin(Guid rowId, string perspectiveName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(perspectiveName);
    var outer = _current.Value;
    _current.Value = (rowId, perspectiveName);
    return new Handle(outer);
  }

  private sealed class Handle((Guid RowId, string PerspectiveName)? outer) : IDisposable {
    public void Dispose() => _current.Value = outer;
  }
}
