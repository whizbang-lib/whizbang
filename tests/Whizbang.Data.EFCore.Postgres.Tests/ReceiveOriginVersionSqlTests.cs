// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2800: a received event is placed in its origin's order by its commit sequence, then by the version its origin
/// appended it at, and by its id only where neither side carries a version. The common case is an event its origin
/// published before stamping it (the default bounded hold running out under load, or SequenceIntegrity.None): it carries
/// no commit sequence, and ids derived inside one cascade sort by a hash. The inbox records the version, the receive chain
/// versions the stream by it and stores it, the cursor keeps each origin's highest applied version, and the straggler
/// test reads it. Every case is arranged so the ids sort against the expected order.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
[Category("Shard4")]
public class ReceiveOriginVersionSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.OriginVersionProbeEvent";
  private const string PERSPECTIVE = "origin_version_probe";
  private const int REWIND_REQUIRED = 32;
  private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();

  [Test]
  public async Task Store_RecordsTheOriginVersion_AndNoneFromAnOlderProducerAsync() {
    await using var s = await _scenarioAsync();
    var versioned = s.Id(1);
    var older = s.Id(2);

    await s.StoreAsync((versioned, s.OriginA, 0, 7L), (older, s.OriginA, 0, null));

    await Assert.That(await s.InboxVersionAsync(versioned)).IsEqualTo(7L);
    await Assert.That(await s.InboxVersionAsync(older)).IsNull().Because("an older producer sends no version");
  }

  [Test]
  public async Task OneClaim_UnstampedEventsOfACascade_AreVersionedByTheirOriginVersion_NotByIdAsync() {
    await using var s = await _scenarioAsync();
    // The origin wrote 9, 5, 1 (versions 1, 2, 3); all went out before their stamp, with ids sorting the other way.
    await s.ReceiveAsync((s.Id(1), s.OriginA, 0, 3L), (s.Id(9), s.OriginA, 0, 1L), (s.Id(5), s.OriginA, 0, 2L));

    await Assert.That(await s.EventIdsInVersionOrderAsync()).IsEquivalentTo([s.Id(9), s.Id(5), s.Id(1)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the origin's version is the order it wrote them in; by id the stream would be stored backward");
    await Assert.That(await s.StoredOriginVersionAsync(s.Id(9))).IsEqualTo(1L)
      .Because("the version is stored with the received event, so a replay and a forward from here keep it");
  }

  [Test]
  public async Task OneClaim_AnUnstampedEvent_TakesItsPlaceAmongStampedOnesByVersionAsync() {
    await using var s = await _scenarioAsync();
    // v1 stamped (seq 10, id 8), v2 unstamped (id 9), v3 stamped (seq 12, id 1). By id, 9 would go last.
    await s.ReceiveAsync((s.Id(1), s.OriginA, 12, 3L), (s.Id(9), s.OriginA, 0, 2L), (s.Id(8), s.OriginA, 10, 1L));

    await Assert.That(await s.EventIdsInVersionOrderAsync()).IsEquivalentTo([s.Id(8), s.Id(9), s.Id(1)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task ALocalEvent_StoresNoOriginVersionAsync() {
    await using var s = await _scenarioAsync();
    await s.ReceiveAsync((s.Id(3), Guid.Empty, 0, 4L));

    await Assert.That(await s.StoredOriginVersionAsync(s.Id(3))).IsNull()
      .Because("a received event of this service is local, and its own version is the origin's");
  }

  [Test]
  public async Task EveryCompletion_KeepsTheHighestAppliedOriginVersion_OfEachOriginInTheMapAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveOneAsync(s.Id(4), s.OriginA, 0, 2L);
    var b1 = await s.ReceiveOneAsync(s.Id(2), s.OriginB, 0, 9L);
    await s.CompleteAsync(last: b1, applied: [a1, b1]);
    var a2 = await s.ReceiveOneAsync(s.Id(1), s.OriginA, 0, 5L);
    await s.CompleteAsync(last: a2, applied: [a2]);
    var a3 = await s.ReceiveOneAsync(s.Id(7), s.OriginA, 0, 3L);
    await s.CompleteAsync(last: a3, applied: [a3]);

    await Assert.That(await s.VersionMarkAsync(s.OriginA)).IsEqualTo(5L)
      .Because("the first origin's version mark lives in the map too, raised and never lowered");
    await Assert.That(await s.VersionMarkAsync(s.OriginB)).IsEqualTo(9L);
  }

  [Test]
  public async Task ACompletionOfEventsWithoutVersions_WritesNoVersionMarkAsync() {
    await using var s = await _scenarioAsync();
    var a1 = await s.ReceiveOneAsync(s.Id(4), s.OriginA, 3, null);

    await s.CompleteAsync(last: a1, applied: [a1]);

    await Assert.That(await s.MapAsync()).IsNull()
      .Because("one origin with no version leaves the map as 903 left it");
  }

  [Test]
  public async Task AnUnstampedCascadeArrivingInItsOriginsOrder_DeclaresNoRewind_WhateverItsIdsAsync() {
    await using var s = await _scenarioAsync();
    var first = await s.ReceiveOneAsync(s.Id(9), s.OriginA, 0, 1L);
    await s.CompleteAsync(last: first, applied: [first]);

    _ = await s.ReceiveOneAsync(s.Id(2), s.OriginA, 0, 2L);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because("it follows the applied event in the origin's order; its lower id says nothing");
  }

  [Test]
  public async Task AnEventArrivingAfterALaterVersionWasApplied_DeclaresTheRewindAsync() {
    await using var s = await _scenarioAsync();
    var later = await s.ReceiveOneAsync(s.Id(1), s.OriginA, 0, 2L);
    await s.CompleteAsync(last: later, applied: [later]);

    var earlier = await s.ReceiveOneAsync(s.Id(9), s.OriginA, 0, 1L);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)earlier))
      .Because("the origin wrote it first; its higher id says nothing");
  }

  [Test]
  public async Task WithoutCompleteMarks_AnEventArrivingAfterALaterVersion_DeclaresTheRewindFromTheLastAppliedEventAsync() {
    await using var s = await _scenarioAsync();
    var later = await s.ReceiveOneAsync(s.Id(1), s.OriginA, 0, 2L);
    await s.CursorAsync(later);

    var earlier = await s.ReceiveOneAsync(s.Id(9), s.OriginA, 0, 1L);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)earlier))
      .Because("a cursor made by another writer compares the newcomer with its origin's last applied event by version");
  }

  /// <summary>
  /// #2945: an event carrying both an origin position and an origin version arrives after events of its origin that carry
  /// neither, with higher ids, were applied. The replay places an event with neither among its origin's positioned events
  /// by id, so those events come after the newcomer: applying the newcomer live applies it out of its origin's order, and
  /// the rewind is needed. The replay itself is the oracle.
  /// </summary>
  [Test]
  public async Task APositionedVersionedEvent_ArrivingAfterUnpositionedUnversionedOnesWithHigherIds_DeclaresWhatTheReplayNeedsAsync() {
    await using var s = await _scenarioAsync();
    var applied = new List<(Guid Id, Guid Origin, long Position, long? Version)> {
      (s.Id(8), s.OriginA, 0, null),
      (s.Id(9), s.OriginA, 0, null),
    };
    foreach (var (id, origin, position, version) in applied) {
      var stored = await s.ReceiveOneAsync(id, origin, position, version);
      await s.CompleteAsync(last: stored, applied: [stored]);
    }
    await s.ClearFlagAsync();
    var newcomer = (Id: s.Id(1), Origin: s.OriginA, Position: 10L, Version: (long?)1L);

    var stored2 = await s.ReceiveOneAsync(newcomer.Id, newcomer.Origin, newcomer.Position, newcomer.Version);

    var needed = _replayPutsItBeforeAnAppliedEvent([.. applied, newcomer], newcomer);
    await Assert.That(needed).IsTrue().Because("precondition: the replay places the two applied events after the newcomer");
    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)stored2))
      .Because("the newcomer belongs before events already applied, so it must declare the rewind the replay needs");
  }

  /// <summary>
  /// The property, with versions: over seeded random streams (one or two origins, every event versioned in its origin's
  /// order, some stamped and some not, any arrival order), every event delivered and applied in turn, then one more. The
  /// replay is the oracle: the marks declare exactly when it folds the newcomer before an applied event of its origin.
  /// When some events carry no version (a producer mid-upgrade) the marks may declare a rewind the replay does not need,
  /// never miss one.
  /// </summary>
  [Test]
  public async Task TheMarks_DeclareWhenTheReplayNeedsIt_WithVersionsAsync() {
    var random = new Random(2800);
    int stragglers = 0, exact = 0;
    for (var run = 0; run < 120; run++) {
      await using var s = await _scenarioAsync();
      var origins = random.Next(2) == 0 ? new[] { s.OriginA } : [s.OriginA, s.OriginB];
      var mixed = run % 4 == 3;
      var count = random.Next(2, 6);
      var tails = Enumerable.Range(1, 9).OrderBy(_ => random.Next()).Take(count).ToArray();
      var events = tails.Select((tail, i) => (Id: s.Id(tail), Origin: origins[random.Next(origins.Length)],
        Position: random.Next(3) == 0 ? (i + 1) * 10L : 0L,
        Version: mixed && random.Next(3) == 0 ? (long?)null : i + 1)).OrderBy(_ => random.Next()).ToArray();
      foreach (var (id, origin, position, version) in events[..^1]) {
        var stored = await s.ReceiveOneAsync(id, origin, position, version);
        await s.CompleteAsync(last: stored, applied: [stored]);
      }
      await s.ClearFlagAsync();
      var newcomer = events[^1];
      _ = await s.ReceiveOneAsync(newcomer.Id, newcomer.Origin, newcomer.Position, newcomer.Version);

      var declared = (await s.FlagAsync()).Flag == REWIND_REQUIRED;
      var needed = _replayPutsItBeforeAnAppliedEvent(events, newcomer);
      var label = $"run {run}: {string.Join(", ", events.Select(e => $"{e.Id.ToString("D")[^1]}@{e.Position}v{e.Version}/{(e.Origin == s.OriginA ? "A" : "B")}"))}";
      if (events.All(e => e.Version is not null)) {
        await Assert.That(declared).IsEqualTo(needed).Because($"every event versioned: exactly the replay's need ({label})");
        exact++;
      } else if (needed) {
        await Assert.That(declared).IsTrue().Because($"a needed rewind is never missed ({label})");
      }
      stragglers += needed ? 1 : 0;
    }
    await Assert.That(exact).IsGreaterThan(60);
    await Assert.That(stragglers).IsGreaterThan(10).Because("a positive control: the mix produces stragglers");
  }

  private static bool _replayPutsItBeforeAnAppliedEvent(
      (Guid Id, Guid Origin, long Position, long? Version)[] events, (Guid Id, Guid Origin, long Position, long? Version) newcomer) {
    var envelopes = events.Select((e, i) => new MessageEnvelope<IEvent> {
      MessageId = new MessageId(e.Id),
      Payload = new LateItemNotedEvent { StreamId = Guid.Empty, Text = "" },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      LocalStreamVersion = i + 1,
      SourceServiceId = e.Origin,
      SourceCommitSequence = e.Position,
      SourceStreamVersion = e.Version,
    }).ToList();
    var order = ReplayEventOrder.Order(envelopes, StreamOrderRule.SequenceFirst).Select(e => e.MessageId.Value).ToList();
    var at = order.IndexOf(newcomer.Id);
    return events[..^1].Any(e => e.Origin == newcomer.Origin && order.IndexOf(e.Id) > at);
  }

  // ===== Helpers =====

  private async Task<Scenario> _scenarioAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @t, 'perspective', @p, 'test-svc', @t, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      cmd.Parameters.AddWithValue("t", EVENT_TYPE);
      cmd.Parameters.AddWithValue("p", PERSPECTIVE);
      await cmd.ExecuteNonQueryAsync();
    }
    return new Scenario(this, conn);
  }

  private sealed class Scenario(ReceiveOriginVersionSqlTests test, NpgsqlConnection conn) : IAsyncDisposable {
    public ValueTask DisposeAsync() => conn.DisposeAsync();

    private readonly string _prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    public Guid Stream { get; } = (Guid)TrackedGuid.New();
    public Guid OriginA { get; } = (Guid)TrackedGuid.New();
    public Guid OriginB { get; } = (Guid)TrackedGuid.New();

    /// <summary>A version 7 id of the scenario's millisecond, ordered by its last digit.</summary>
    public Guid Id(int tail) => Guid.Parse($"{_prefix}8000-{tail:D12}");

    /// <summary>Stores one delivery through store_inbox_messages (a zero position is none, a null version none).</summary>
    public async Task StoreAsync(params (Guid Id, Guid Origin, long Position, long? Version)[] rows) {
      var inbox = "[" + string.Join(",", rows.Select(r => $$"""
        {"MessageId": "{{r.Id}}", "HandlerName": "H", "MessageType": "{{EVENT_TYPE}}", "EnvelopeType": "MessageEnvelope",
          "Envelope": {"p": {"Probe": 1}, "h": []}, "Metadata": {}, "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true,
          "Flags": 0, "SourceServiceId": "{{r.Origin}}", "SourceCommitSequence": {{r.Position}},
          "SourceStreamVersion": {{(r.Version is { } v ? v.ToString(CultureInfo.InvariantCulture) : "null")}}}
        """)) + "]";
      await _execAsync("SELECT * FROM store_inbox_messages(@p::jsonb, NULL::uuid, NULL::timestamptz, NOW(), 4)", ("p", inbox));
    }

    /// <summary>One delivery through the real inbox chain, in its own claim, then the stamp.</summary>
    public async Task ReceiveAsync(params (Guid Id, Guid Origin, long Position, long? Version)[] rows) {
      var instance = (Guid)TrackedGuid.New();
      await StoreAsync(rows);
      await _execAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@e)",
        ("i", instance), ("e", rows.Select(r => r.Id).ToArray()));
      await _execAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
      await _execAsync("SELECT stamp_pending_commit_sequences()");
    }

    public async Task<Guid> ReceiveOneAsync(Guid id, Guid origin, long position, long? version) {
      await ReceiveAsync((id, origin, position, version));
      return id;
    }

    public async Task CompleteAsync(Guid last, Guid[] applied) {
      await _execAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE stream_id = @s AND event_id = ANY(@e)",
        ("s", Stream), ("e", applied));
      await using var context = test.CreateDbContext();
      await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json).CompletePerspectiveAsync(
        [new PerspectiveCursorCompletion {
          StreamId = Stream, PerspectiveName = PERSPECTIVE, LastEventId = last, ProcessedEventIds = applied,
          Status = PerspectiveProcessingStatus.Completed,
        }], [], debugMode: false);
    }

    public Task CursorAsync(Guid last) => _execAsync(
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @l, 2)",
      ("s", Stream), ("p", PERSPECTIVE), ("l", last));

    public Task ClearFlagAsync() => _execAsync(
      "UPDATE wh_perspective_cursors SET status = 2 WHERE stream_id = @s AND perspective_name = @p", ("s", Stream), ("p", PERSPECTIVE));

    public async Task<long?> InboxVersionAsync(Guid id) =>
      await _scalarAsync("SELECT source_stream_version FROM wh_inbox WHERE message_id = @e", ("e", id)) is long v ? v : null;

    public async Task<long?> StoredOriginVersionAsync(Guid id) =>
      await _scalarAsync("SELECT origin_stream_version FROM wh_event_store WHERE event_id = @e", ("e", id)) is long v ? v : null;

    public async Task<long?> VersionMarkAsync(Guid origin) =>
      await _scalarAsync("""
        SELECT (mark_other_origins -> (@o::text) ->> 'w')::bigint FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p
        """, ("s", Stream), ("p", PERSPECTIVE), ("o", origin)) is long v ? v : null;

    public async Task<string?> MapAsync() =>
      await _scalarAsync("SELECT mark_other_origins::text FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p",
        ("s", Stream), ("p", PERSPECTIVE)) as string;

    public async Task<List<Guid>> EventIdsInVersionOrderAsync() {
      var ids = new List<Guid>();
      await using var cmd = new NpgsqlCommand("SELECT event_id FROM wh_event_store WHERE stream_id = @s ORDER BY version", conn);
      cmd.Parameters.AddWithValue("s", Stream);
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        ids.Add(r.GetGuid(0));
      }
      return ids;
    }

    public async Task<(int Flag, Guid? Trigger)> FlagAsync() {
      await using var cmd = new NpgsqlCommand(
        "SELECT status & 32, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p", conn);
      cmd.Parameters.AddWithValue("s", Stream);
      cmd.Parameters.AddWithValue("p", PERSPECTIVE);
      await using var r = await cmd.ExecuteReaderAsync();
      if (!await r.ReadAsync()) {
        return (0, null);
      }
      Guid? trigger = await r.IsDBNullAsync(1) ? null : r.GetGuid(1);
      return (r.GetInt32(0), trigger);
    }

    private async Task<object?> _scalarAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        cmd.Parameters.AddWithValue(name, value);
      }
      return await cmd.ExecuteScalarAsync();
    }

    private async Task _execAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        cmd.Parameters.AddWithValue(name, value);
      }
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) { /* drain */ }
    }
  }
}
