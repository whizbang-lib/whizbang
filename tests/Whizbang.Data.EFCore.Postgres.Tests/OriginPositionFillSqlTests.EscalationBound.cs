// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3220 item 6: migration 1476 escalated, once, the pre-1210 events already answered unknown three times, the default of
/// <c>UnknownAnswersBeforeResolution</c>. A service configured with another bound got the wrong events awaiting an
/// operator: with five, the events answered three or four times; with two, none of those answered twice. The position
/// ask is given the configured bound every cycle, so its first call corrects that backfill to it, once.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
public partial class OriginPositionFillSqlTests {
  private const string ESCALATION_BOUND_MARKER = "origin_position_escalated_bound";

  private static Task<long> _escalatedAsync(Npgsql.NpgsqlConnection conn, Guid eventId) =>
    _scalarAsync(conn, $"SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = '{eventId}' AND escalated_at IS NOT NULL");

  private static async Task<Guid> _answeredAsync(Npgsql.NpgsqlConnection conn, Guid origin, int answers, bool escalated) {
    var (phantom, _) = await _phantomAsync(conn, origin);
    await _execAsync(conn, $"""
      UPDATE wh_origin_position_unknown
      SET answers = {answers}, recorded_at = '{_t0.AddDays(-30):O}', escalated_at = {(escalated ? $"'{_t0.AddDays(-30):O}'" : "NULL")}
      WHERE event_id = '{phantom}'
      """);
    return phantom;
  }

  [Test]
  public async Task Ask_WithABoundAboveTheBackfillsThree_WithdrawsTheEscalationsBelowIt_OnceAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var three = await _answeredAsync(conn, origin, 3, escalated: true);
    var four = await _answeredAsync(conn, origin, 4, escalated: true);
    var five = await _answeredAsync(conn, origin, 5, escalated: true);
    var store = _store();

    _ = await store.AskAsync(10, 10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), 5, 2.0, _t0, CancellationToken.None);

    await Assert.That((await _escalatedAsync(conn, three), await _escalatedAsync(conn, four))).IsEqualTo((0L, 0L))
      .Because("with a bound of five, an event answered unknown three or four times is not yet left for an operator");
    await Assert.That(await _escalatedAsync(conn, five)).IsEqualTo(1L).Because("an event at the bound stays escalated");
    await Assert.That((await store.AwaitingOperatorAsync(CancellationToken.None)).Single(a => a.OriginServiceId == origin).Awaiting)
      .IsEqualTo(1L);
    await Assert.That(await _scalarAsync(conn, $"SELECT setting_value::bigint FROM wh_settings WHERE setting_key = '{ESCALATION_BOUND_MARKER}'"))
      .IsEqualTo(5L).Because("the bound the backfill was corrected to is recorded");

    // Once: an escalation made after the correction, here at four by a later answer under some other rule, is left alone.
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET escalated_at = '{_t0:O}' WHERE event_id = '{four}'");
    _ = await store.AskAsync(10, 10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), 5, 2.0, _t0.AddHours(1), CancellationToken.None);

    await Assert.That(await _escalatedAsync(conn, four)).IsEqualTo(1L).Because("the correction runs once, not every cycle");
  }

  [Test]
  public async Task Ask_WithABoundBelowTheBackfillsThree_EscalatesTheEventsAtOrPastIt_OnceAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var once = await _answeredAsync(conn, origin, 1, escalated: false);
    var twice = await _answeredAsync(conn, origin, 2, escalated: false);
    var store = _store();

    _ = await store.AskAsync(10, 10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), 2, 2.0, _t0, CancellationToken.None);

    await Assert.That(await _escalatedAsync(conn, twice)).IsEqualTo(1L)
      .Because("with a bound of two, an event answered unknown twice with no origin copy held is left for an operator");
    await Assert.That(await _escalatedAsync(conn, once)).IsEqualTo(0L).Because("below the bound it is not");
    await Assert.That((await store.AwaitingOperatorAsync(CancellationToken.None)).Single(a => a.OriginServiceId == origin).Awaiting)
      .IsEqualTo(1L);
  }

  [Test]
  public async Task Ask_WithoutABound_ThePreviousReleasesCall_LeavesTheBackfillAsItIsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var three = await _answeredAsync(conn, origin, 3, escalated: true);

    _ = await _store().AskAsync(10, 10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(await _escalatedAsync(conn, three)).IsEqualTo(1L)
      .Because("an instance that passes no bound cannot say which bound the backfill belongs to");
    await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM wh_settings WHERE setting_key = '{ESCALATION_BOUND_MARKER}'"))
      .IsEqualTo(0L);
  }
}
