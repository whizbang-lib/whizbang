// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2701: an event its origin answered unknown is asked once more after <c>UnknownRecheckAfter</c>, so an origin that can
/// place it later (one that came to index the events it archived to an object store) still fills it. Asking again
/// restarts the wait, so a still-unknown event is asked once per interval, never every lap.
/// </summary>
public partial class OriginPositionFillSqlTests {
  [Test]
  public async Task Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var stale = await _seedAsync(conn, origin, null, minutesAgo: 50);
    var recent = await _seedAsync(conn, origin, null, minutesAgo: 49);
    await _fillAsync(conn, origin, [], [], unknown: [stale, recent]);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET recorded_at = '{_t0.AddDays(-2):O}' WHERE event_id = '{stale}'");
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET recorded_at = '{_t0.AddHours(-1):O}' WHERE event_id = '{recent}'");
    var store = _store();

    var first = await store.AskAsync(10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), _t0, CancellationToken.None);
    var nextLap = await store.AskAsync(10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), _t0.AddMinutes(30), CancellationToken.None);
    var aDayLater = await store.AskAsync(10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), _t0.AddDays(1), CancellationToken.None);

    await Assert.That(first!.EventIds).IsEquivalentTo([stale])
      .Because("an unknown answer a day old is asked again; one an hour old is not yet");
    await Assert.That(nextLap!.EventIds).IsEmpty()
      .Because("asking again restarts the wait, so the next lap leaves it out");
    await Assert.That(aDayLater!.EventIds).IsEquivalentTo([stale, recent], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each is asked once per interval");
  }

  [Test]
  public async Task Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var unknown = await _seedAsync(conn, origin, null, minutesAgo: 50);
    await _fillAsync(conn, origin, [], [], unknown: [unknown]);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET recorded_at = '{_t0.AddDays(-30):O}'");

    var ask = await _store().AskAsync(10, TimeSpan.FromMinutes(30), _t0, CancellationToken.None);

    await Assert.That(ask!.EventIds).IsEmpty()
      .Because("the overload without a recheck, the one an instance of the previous release calls, keeps the old rule");
  }
}
