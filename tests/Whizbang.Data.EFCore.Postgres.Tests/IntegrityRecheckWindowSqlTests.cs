// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2815, against the real ledger: a stream-level re-check answer proves only the slice it covered. The origin caps every
/// windowed answer at its audit window cap, so a row recorded over a wider window was asked for again and again and only
/// its first slice ever came back; a deficit whose repair landed further on never closed. Now a row proven over the slice
/// has its window start moved to the slice's end, so the next re-check asks for the rest, and a row proven over its whole
/// window is forgotten as healed. Rows that are open after a deploy heal this way with no repair of their data.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/907_ARecheckWalksAWideWindow.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityRecheckWindowSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.ThingsAppliedCollectiveEvent, Upstream.Contracts";
  private const string CLOSED = "whizbang.stream_integrity.ledger_buckets_closed";
  private const long ROW_UNTIL = 4_272_641;
  private const long CAP = 500_000;
  private static readonly DateTimeOffset _t0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task ADeficitHealedPastTheFirstSlice_IsWalkedToItsEnd_AndClosesAsync() {
    // The scenario #2815 was found in: a deficit row over [0, 4,272,641) whose repair landed at 2,022,318. The re-check
    // asks over the row's window and gets 500,000 positions back at a time.
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    var row = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, row, deficit: true);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [row], 0, ROW_UNTIL);
    await _localDigestAsync(conn, origin, type, row.StreamId);   // the repair landed: this service holds the stream

    for (long since = 0; since < ROW_UNTIL; since += CAP) {
      var through = Math.Min(since + CAP, ROW_UNTIL);
      // The re-check asks for what is left of the row's window.
      var claimed = await _claimAsync(coordinator, origin);
      await Assert.That((claimed.WindowFrom, claimed.WindowUntil)).IsEqualTo(((long?)since, (long?)ROW_UNTIL));
      // The slice holding the landed event names the stream, and it matches; every other slice names nothing of it.
      var named = since <= 2_022_318 && 2_022_318 < through;
      var outcome = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
        OriginServiceId = origin,
        Since = since,
        Through = through,
        Matched = named ? [row] : [],
        UnnamedTypes = [type],
        PageAfterStreamId = Guid.Empty,
        PresentStreams = named ? [row.StreamId] : [],
      });
      var last = through == ROW_UNTIL;
      await Assert.That(outcome!.HealAges).Count().IsEqualTo(last ? 1 : 0);
      await Assert.That(outcome.Advanced).IsEqualTo(last ? 0 : 1);
    }

    await Assert.That(await _rowExistsAsync(conn, origin, row.StreamId)).IsFalse().Because("the whole window is proven");
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(1L);
  }

  [Test]
  public async Task ASliceProvesOnlyTheRowsItCovers_AndLeavesTheRestAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    IntegrityRepairLedger.DivergenceKey Key(string t) => new(origin, null, t, TrackedGuid.New().Value);
    var matchedInside = Key(type);         // matched, window inside the slice: healed
    var matchedWide = Key(type);           // matched, window past the slice: moved on
    var matchedEarlier = Key(type);        // matched, window starts before the slice: not proven
    var unnamedDeficit = Key(type);        // a deficit the page did not name: moved on
    var unnamedSurplusHeld = Key(type);    // a surplus of a stream held here the page did not name: not proven
    var unnamedSurplusAbsent = Key(type);  // a surplus of a stream held nowhere here: healed
    var otherType = Key("Contracts.Other");
    var wholeHistory = Key(type);
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    foreach (var key in new[] { matchedInside, matchedWide, matchedEarlier, unnamedDeficit, otherType, wholeHistory, lane }) {
      await _reportAsync(coordinator, key, deficit: true);
    }
    await _reportAsync(coordinator, unnamedSurplusHeld, deficit: false);
    await _reportAsync(coordinator, unnamedSurplusAbsent, deficit: false);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [matchedInside], 100, 300);
    await coordinator.IntegrityStampRepairWindowsAsync(
      origin, [matchedWide, unnamedDeficit, unnamedSurplusHeld, unnamedSurplusAbsent, otherType, lane], 100, 900);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [matchedEarlier], 50, 900);
    await _localDigestAsync(conn, origin, type, unnamedSurplusHeld.StreamId);

    var outcome = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 100,
      Through = 500,
      Matched = [matchedInside, matchedWide, matchedEarlier],
      UnnamedTypes = [type],
      PageAfterStreamId = Guid.Empty,
      PresentStreams = [matchedInside.StreamId, matchedWide.StreamId, matchedEarlier.StreamId],
    });

    await Assert.That(outcome!.HealAges).Count().IsEqualTo(1);
    await Assert.That(outcome.Advanced).IsEqualTo(3);
    await Assert.That(await _rowExistsAsync(conn, origin, matchedInside.StreamId)).IsFalse();
    await Assert.That(await _windowAsync(conn, origin, matchedWide.StreamId)).IsEqualTo((500L, 900L));
    await Assert.That(await _windowAsync(conn, origin, matchedEarlier.StreamId)).IsEqualTo((50L, 900L))
      .Because("the history before the slice was not compared");
    await Assert.That(await _windowAsync(conn, origin, unnamedDeficit.StreamId)).IsEqualTo((500L, 900L));
    await Assert.That(await _windowAsync(conn, origin, unnamedSurplusHeld.StreamId)).IsEqualTo((100L, 900L))
      .Because("what this service holds of the stream may be the surplus, and the slice compared none of it");
    await Assert.That(await _windowAsync(conn, origin, unnamedSurplusAbsent.StreamId)).IsEqualTo((500L, 900L));
    await Assert.That(await _windowAsync(conn, origin, otherType.StreamId, "Contracts.Other")).IsEqualTo((100L, 900L));
    await Assert.That(await _rowExistsAsync(conn, origin, wholeHistory.StreamId)).IsTrue();
    await Assert.That(await _windowAsync(conn, origin, Guid.Empty)).IsEqualTo((100L, 900L)).Because("a type lane is not a stream");
  }

  [Test]
  public async Task AStreamOutsideThePagesBounds_IsNotJudgedAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    var low = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Parse("10000000-0000-7000-8000-000000000000"));
    var inside = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Parse("20000000-0000-7000-8000-000000000000"));
    var high = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Parse("30000000-0000-7000-8000-000000000000"));
    foreach (var key in new[] { low, inside, high }) {
      await _reportAsync(coordinator, key, deficit: true);
    }
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [low, inside, high], 0, 900);

    var outcome = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 0,
      Through = 500,
      UnnamedTypes = [type],
      PageAfterStreamId = low.StreamId,
      PageThroughStreamId = Guid.Parse("2fffffff-0000-7000-8000-000000000000"),
    });

    await Assert.That(outcome!.Advanced).IsEqualTo(1);
    await Assert.That(await _windowAsync(conn, origin, low.StreamId)).IsEqualTo((0L, 900L)).Because("the page starts after it");
    await Assert.That(await _windowAsync(conn, origin, inside.StreamId)).IsEqualTo((500L, 900L));
    await Assert.That(await _windowAsync(conn, origin, high.StreamId)).IsEqualTo((0L, 900L)).Because("a later page covers it");
  }

  [Test]
  public async Task WithoutPageBounds_NoUnnamedRowIsJudgedAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    var row = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, row, deficit: true);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [row], 0, 900);

    var outcome = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 0,
      Through = 500,
      UnnamedTypes = [type],
    });

    await Assert.That((outcome!.HealAges.Count, outcome.Advanced)).IsEqualTo((0, 0));
    await Assert.That(await _windowAsync(conn, origin, row.StreamId)).IsEqualTo((0L, 900L));
  }

  [Test]
  public async Task ARowAMarkHadClosed_IsRemovedButNotCountedClosedAgainAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    var row = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, row, deficit: true);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [row], 100, 300);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = NOW() WHERE origin_service_id = $1", origin);

    var outcome = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 100,
      Through = 500,
      Matched = [row],
    });

    await Assert.That(outcome!.HealAges).Count().IsEqualTo(1);
    await Assert.That(await _rowExistsAsync(conn, origin, row.StreamId)).IsFalse();
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(0L).Because("the mark already counted the row closed");
  }

  [Test]
  public async Task WithOnlySomeStreamsAsked_OnlyTheirRowsAreJudgedBySilenceAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    var asked = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var notAsked = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    foreach (var key in new[] { asked, notAsked }) {
      await _reportAsync(coordinator, key, deficit: true);
    }
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [asked, notAsked], 0, 900);

    var outcome = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 0,
      Through = 500,
      UnnamedTypes = [type],
      PageAfterStreamId = Guid.Empty,
      OnlyStreams = [asked.StreamId],
    });

    await Assert.That(outcome!.Advanced).IsEqualTo(1);
    await Assert.That(await _windowAsync(conn, origin, asked.StreamId)).IsEqualTo((500L, 900L));
    await Assert.That(await _windowAsync(conn, origin, notAsked.StreamId)).IsEqualTo((0L, 900L))
      .Because("the answer said nothing of a stream it was not asked for");
  }

  [Test]
  public async Task TheByStreamWindowFold_EqualsThePagedFoldForTheAskedStreams_AndNamesNoOtherAsync() {
    var (coordinator, _, conn, _, _) = await _arrangeAsync();
    var type = "Contracts.ByStreamProbe" + TrackedGuid.New().Value.ToString("N");
    var baseSeq = await _scalarAsync<long>(conn, "SELECT COALESCE(MAX(commit_sequence), 0) + 1000 FROM wh_event_store");
    Guid[] streams = [TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value];
    for (var i = 0; i < streams.Length; i++) {
      await _ownEventAsync(conn, streams[i], type, baseSeq + i, i == 2 ? "tenant-x" : null);   // inside the window
      await _ownEventAsync(conn, streams[i], type, baseSeq + 100 + i);    // past its end
    }
    var asked = new[] { streams[0], streams[2], TrackedGuid.New().Value };
    IWorkCoordinator work = coordinator;

    var byStream = await work.ComputeStreamDigestsWindowedForStreamsAsync([type], baseSeq, baseSeq + 50, asked, TimeSpan.Zero);
    var paged = await work.ComputeStreamDigestsWindowedAsync(null, [type], baseSeq, baseSeq + 50, null, 100, TimeSpan.Zero);
    var nothingSettled = await work.ComputeStreamDigestsWindowedForStreamsAsync([type], long.MaxValue - 1, null, asked, TimeSpan.Zero);

    await Assert.That(byStream!.ComputedThrough).IsEqualTo(baseSeq + 50);
    await Assert.That(byStream.Digests.Select(d => (d.StreamId, d.DigestLo, d.DigestHi, d.EventCount, d.IdLo, d.IdHi)))
      .IsEquivalentTo(paged!.Digests.Where(d => asked.Contains(d.StreamId)).Select(d => (d.StreamId, d.DigestLo, d.DigestHi, d.EventCount, d.IdLo, d.IdHi)))
      .Because("the same fold of the same window, of the asked streams only");
    await Assert.That(byStream.Digests.Select(d => (d.StreamId, d.TenantScope)))
      .IsEquivalentTo([(streams[0], (string?)null), (streams[2], "tenant-x")]);
    await Assert.That((nothingSettled!.Digests.Count, nothingSettled.ComputedThrough)).IsEqualTo((0, long.MaxValue - 1))
      .Because("nothing settled at or above the start: an empty, honest answer whose watermark stays put");
  }

  [Test]
  public async Task TheByStreamWindowFold_OfALaneWithNothingSettled_IsEmptyAndClaimsNothingAsync() {
    var (coordinator, _, _, _, _) = await _arrangeAsync();

    var folded = await ((IWorkCoordinator)coordinator).ComputeStreamDigestsWindowedForStreamsAsync(
      null, 40, null, [TrackedGuid.New().Value], TimeSpan.Zero);

    await Assert.That((folded!.Digests.Count, folded.ComputedThrough)).IsEqualTo((0, 40L))
      .Because("a database with no event of its own has nothing settled, and the watermark stays at the start");
  }

  private static async Task _ownEventAsync(NpgsqlConnection conn, Guid stream, string type, long sequence, string? tenant = null) {
    var id = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at)
      VALUES ($1, $2, $2, 'TestAggregate', $3, CASE WHEN $5::text = '' THEN 'null'::jsonb ELSE jsonb_build_object('t', $5::text) END, $4, $4, 0,
              NOW() - INTERVAL '2 hours')
      """, id, stream, type, sequence, tenant ?? string.Empty);
    await _execAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES ($1, '{}'::jsonb, '{}'::jsonb)", id);
  }

  // ===== helpers =====

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, StreamIntegrityMetrics Metrics,
      NpgsqlConnection Conn, Guid Origin, string Type)> _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    var metrics = new StreamIntegrityMetrics(whizbangMetrics);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, metrics));
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    var type = await _scalarAsync<string>(conn, "SELECT normalize_event_type($1)", MESSAGE_TYPE);
    return (coordinator, metrics, conn, TrackedGuid.New().Value, type);
  }

  [After(Test)]
  public async Task DisposeAsync() {
    foreach (var conn in _connections) {
      await conn.DisposeAsync();
    }
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private static async Task _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, bool deficit) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, 11, 21, 0, 0, IsDeficit: deficit, DeficitEvents: deficit ? 1 : -1)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  private async Task<IntegrityRepairDrainItem> _claimAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, Guid origin) {
    // Each pass claims as a later tick would: the last claim stamped the row, so the threshold moves with the clock.
    _claimClock = _claimClock.AddDays(1);
    var claimed = await coordinator.IntegrityClaimLedgerRecheckAsync(
      [origin], _claimClock, _claimClock, 10, IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));
    return claimed.Single();
  }

  private DateTimeOffset _claimClock = _t0;

  // This service's stored digest of one stream bucket of the origin's lane.
  private static Task _localDigestAsync(NpgsqlConnection conn, Guid origin, string type, Guid stream) =>
    _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      VALUES ($1, '', $2, $3, 1, 1, 1)
      """, origin, type, stream);

  private static async Task<bool> _rowExistsAsync(NpgsqlConnection conn, Guid origin, Guid stream) =>
    await _scalarAsync<bool>(conn,
      "SELECT EXISTS (SELECT 1 FROM wh_integrity_ledger WHERE origin_service_id = $1 AND stream_id = $2)", origin, stream);

  private static async Task<(long From, long Until)> _windowAsync(NpgsqlConnection conn, Guid origin, Guid stream, string? type = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT window_from, window_until FROM wh_integrity_ledger
      WHERE origin_service_id = $1 AND stream_id = $2 AND ($3 = '' OR event_type = $3)
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    cmd.Parameters.Add(new NpgsqlParameter { Value = type ?? string.Empty });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static long _how(StreamIntegrityMetrics metrics, string instrument, string how) {
    long total = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (i, l) => {
        if (i.Meter == metrics.LedgerBucketsOpened.Meter && i.Name == instrument) {
          l.EnableMeasurementEvents(i);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "how" && Equals(tag.Value, how)) {
          total += value;
        }
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return total;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
