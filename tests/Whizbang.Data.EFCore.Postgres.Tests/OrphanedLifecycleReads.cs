// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>Reads a window of unfinished lifecycles that ends at the database's clock, as a start does.</summary>
internal static class OrphanedLifecycleReads {
  /// <summary>The first page of the unfinished events of the last <paramref name="lookback"/>.</summary>
  public static async Task<IReadOnlyList<OrphanedLifecycleEvent>> OrphansOfTheLastAsync(
      this IWorkCoordinator coordinator, Dictionary<string, IReadOnlyList<string>> perspectivesPerEventType, TimeSpan lookback, int maxOrphans = 100) {
    var now = await coordinator.GetDatabaseTimeAsync();
    var page = await coordinator.GetOrphanedLifecycleEventsAsync(perspectivesPerEventType, new OrphanedLifecycleWindow(now - lookback, now), after: null, maxOrphans);
    return page.Events;
  }
}
