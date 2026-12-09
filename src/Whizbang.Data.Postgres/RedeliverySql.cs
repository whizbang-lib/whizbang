// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The rules a redelivery selection applies, in SQL, written once for every place that selects what an origin ships:
/// its live event store, and its archive (#2970).
/// </summary>
/// <docs>resilience/stream-integrity#redelivery-ships-only-what-the-origin-wrote</docs>
internal static class RedeliverySql {
  /// <summary>
  /// #2032: the event was written by the service named by <paramref name="authoredBy"/>: it records no origin, and its
  /// stored first hop names that service, names no service, or is absent. A received event is refused by every receiver,
  /// so shipping it is pure cost. Service names compare without case and surrounding spaces.
  /// </summary>
  /// <param name="origin">The event's origin column (or <c>NULL</c> when the caller already knows it has none).</param>
  /// <param name="metadata">The event's stored envelope metadata, as <c>jsonb</c>.</param>
  /// <param name="authoredBy">The answering service's name, as <c>text</c>.</param>
  /// <returns>A boolean SQL expression.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SelectRedeliveryEventsTests.cs:Select_AuthoredBy_ShipsOnlyEventsTheAnsweringServiceWroteAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.cs</tests>
  public static string WrittenBy(string origin, string metadata, string authoredBy) =>
    $"""
    ({origin} IS NULL
          AND COALESCE(NULLIF(lower(btrim(COALESCE(
                ({metadata} -> 'Hops') -> 0 -> 'si' ->> 'sn',
                ({metadata} -> 'Hops') -> 0 -> 'ServiceInstance' ->> 'ServiceName'))), ''), 'unknown')
              IN ('unknown', lower(btrim({authoredBy}))))
    """;
}
