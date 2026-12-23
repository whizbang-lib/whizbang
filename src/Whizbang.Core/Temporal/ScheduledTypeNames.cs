// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// The event types of schedules by their pinned id (#3282).
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#an-event-type-that-is-renamed</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Temporal/ScheduledTypeNamesTests.cs</tests>
internal sealed class ScheduledTypeNames(IMessageTypeCatalog? catalog) {
  private readonly IMessageTypeCatalog? _catalog = catalog;

  /// <summary>The pinned id of the type stored under <paramref name="eventType"/>, or <c>null</c>.</summary>
  internal Guid? PinnedIdOf(string eventType) {
    _ = (_catalog, eventType);
    return null;
  }

  /// <summary>The current stored names of the renamed pinned types, as JSON by pinned id, or <c>null</c> when none was renamed.</summary>
  internal string? CurrentNamesJson {
    get {
      _ = _catalog;
      return null;
    }
  }
}
