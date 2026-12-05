// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using static Whizbang.Data.EFCore.Postgres.Tests.EventCategoryMatrix.EventCategoryScenario;

namespace Whizbang.Data.EFCore.Postgres.Tests.EventCategoryMatrix;

/// <summary>
/// The event-category matrix, integrity rows: every category of event, produced through the path that stores it, is
/// answered by a re-check exactly as the paged audit answers it (#2815), and a locally written event the drain sent
/// without its position is recorded so (#2825).
/// </summary>
/// <docs>resilience/stream-integrity#every-category-of-event</docs>
[Category("Shard4")]
[Category("EventCategoryMatrix")]
public class IntegrityByEventCategoryTests : EFCoreTestBase {
  /// <summary>Every category.</summary>
  public static IEnumerable<EventCategory> Categories() => AllCategories();

  private Task<EventCategoryScenario> _scenarioAsync() => StartAsync(ConnectionString, CreateDbContext);

  // The categories the digest leaves out of this service's own lane: ephemeral events are never counted, and a
  // received event is audited in its origin's lane, not this service's.
  private static bool _outOfTheLocalLane(EventCategory category) =>
    category is EventCategory.Ephemeral or EventCategory.EphemeralReaped || IsReceived(category);

  // ── #2815: a re-check by streams answers each category as the paged audit does ───────────────────────────────

  [Test]
  [MethodDataSource(nameof(Categories))]
  public async Task ARecheckByStreams_AnswersTheStreamAsThePagedAuditDoes_LockInAsync(EventCategory category) {
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);
    await s.ExecAsync("SELECT stamp_pending_commit_sequences()");
    await s.ExecAsync("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '2 hours' WHERE stream_id = @s", ("s", stream.Stream));
    var until = await s.ScalarAsync<long>("SELECT COALESCE(MAX(commit_sequence), 0) + 1 FROM wh_event_store");
    await using var context = CreateDbContext();
    IWorkCoordinator work = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions());

    var byStream = await work.ComputeStreamDigestsWindowedForStreamsAsync(null, 0, until, [stream.Stream], TimeSpan.Zero);
    var paged = await work.ComputeStreamDigestsWindowedAsync(null, null, 0, until, null, 10_000, TimeSpan.Zero);

    var asked = byStream!.Digests.Select(d => (d.EventType, d.DigestLo, d.DigestHi, d.EventCount, d.IdLo, d.IdHi)).ToList();
    await Assert.That(asked)
      .IsEquivalentTo(paged!.Digests.Where(d => d.StreamId == stream.Stream).Select(d => (d.EventType, d.DigestLo, d.DigestHi, d.EventCount, d.IdLo, d.IdHi)))
      .Because($"{category}: the same fold of the same window, for the asked stream");
    await Assert.That(asked.Count == 0).IsEqualTo(_outOfTheLocalLane(category))
      .Because(_outOfTheLocalLane(category)
        ? $"{category} is not counted in this service's own lane"
        : $"{category} is counted in this service's own lane");
  }

  // ── #2825: an event sent without its position is recorded so ──────────────────────────────────────────────────

  /// <summary>The categories this service writes (a received event is sent on by its origin, with its origin's position).</summary>
  public static IEnumerable<EventCategory> WrittenHere() => AllCategories().Where(c => !IsReceived(c));

  [Test]
  [MethodDataSource(nameof(WrittenHere))]
  public async Task AnEventTheStampMarked_ThatTheDrainSentWithoutItsPosition_IsRecordedSo_LockInAsync(EventCategory category) {
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);
    var last = stream.EventIds[^1];
    // The drain fetched the last event's outbox row before the stamp: the row is still waiting when the stamp runs.
    await s.ExecAsync("""
      INSERT INTO wh_outbox (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts,
                             created_at, stream_id, partition_number, is_event)
      VALUES (@id, 'probe-topic', @t, 'env', '{"p":{}}'::jsonb, '{}'::jsonb, 1, 0, NOW(), @s, 0, true)
      ON CONFLICT (message_id) DO UPDATE SET destination = 'probe-topic', published_at = NULL, processed_at = NULL
      """, ("id", last), ("t", EVENT_TYPE), ("s", stream.Stream));
    await s.ExecAsync("UPDATE wh_event_store SET commit_sequence = NULL, published_with_sequence = NULL WHERE event_id = @e", ("e", last));
    await s.ExecAsync("SELECT stamp_pending_commit_sequences(100)");
    var marked = await s.ScalarAsync<bool?>("SELECT published_with_sequence FROM wh_event_store WHERE event_id = @e", ("e", last));

    await using var cmd = s.Command("SELECT wh_complete_outbox_published_as_sent(@ids, FALSE, NULL::BIGINT[], @unpositioned)");
    cmd.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, new[] { last });
    cmd.Parameters.AddWithValue("unpositioned", NpgsqlDbType.Array | NpgsqlDbType.Uuid, new[] { last });
    await cmd.ExecuteScalarAsync();

    var recorded = await s.ScalarAsync<bool?>("SELECT published_with_sequence FROM wh_event_store WHERE event_id = @e", ("e", last));
    await Assert.That(marked == true).IsTrue().Because($"precondition: the stamp marked the {category} event whose row was waiting");
    await Assert.That(recorded == false).IsTrue().Because($"{category}: the drain sent it without its position, so no consumer holds one");
  }
}
