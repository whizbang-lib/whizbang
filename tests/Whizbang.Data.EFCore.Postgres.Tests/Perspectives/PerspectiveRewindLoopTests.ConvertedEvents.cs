// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>An event only a converter reads: no perspective applies it, and each becomes what its kind says, or nothing.</summary>
public sealed record LegacyItemEvent : IEvent {
  /// <summary>The item.</summary>
  [StreamId] public Guid StreamId { get; init; }
  /// <summary>What happened to it.</summary>
  public string Kind { get; init; } = string.Empty;
}

/// <summary>
/// #2837: an event a converter turns into one a perspective applies. It used to reach the read model only when that was
/// rebuilt, so a live row and a rebuilt one differed. Here the schema step writes the associations, the database queues the
/// work, and the real worker, rewind and rebuild each have to fold the same stream into the same row.
/// </summary>
public partial class PerspectiveRewindLoopTests {
  private sealed class LegacyItemConverter : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(LegacyItemEvent)];
    public IReadOnlyList<Type> TargetTypes => [typeof(ItemProgressStartedEvent), typeof(ItemProgressCompletedEvent), typeof(SampleOrderCreatedEvent)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is LegacyItemEvent { Kind: not "declined" };
    public IEvent Upcast(IEvent storedEvent) {
      var legacy = (LegacyItemEvent)storedEvent;
      return legacy.Kind switch {
        "started" => new ItemProgressStartedEvent { StreamId = legacy.StreamId },
        "completed" => new ItemProgressCompletedEvent { StreamId = legacy.StreamId },
        _ => new SampleOrderCreatedEvent { OrderId = new TestOrderId(legacy.StreamId), Amount = 7m },
      };
    }
  }

  private const string TRAIL = "SELECT COALESCE((SELECT data->>'Trail' FROM wh_per_item_trail__store WHERE id = @id), '(no row)')";

  /// <summary>
  /// The same history already in its new types is the control: whatever the converted one does that this doesn't is the
  /// conversion's.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ConvertedEvents_FoldIntoTheSameRow_Live_Rewound_AndRebuiltAsync(bool converted) {
    var ct = CancellationToken.None;
    var streamId = (Guid)TrackedGuid.New();
    await using var pipeline = _composePipeline(new RewindCountingLogger(), snapshots: false, new LegacyItemConverter());
    await using var conn = await _openAsync(ct);
    await pipeline.RegisterAsync(conn, ct);
    await using (var dbContext = CreateDbContext()) {
      await dbContext.EnsureWhizbangDatabaseInitializedAsync(serviceProvider: pipeline.Services);
    }
    var first = Guid.CreateVersion7(_minted);
    IEvent[] events = [
      new LegacyItemEvent { StreamId = streamId, Kind = "started" },
      new ItemProgressCompletedEvent { StreamId = streamId },
      new LegacyItemEvent { StreamId = streamId, Kind = "declined" },
      new LegacyItemEvent { StreamId = streamId, Kind = "an order" },
      new LegacyItemEvent { StreamId = streamId, Kind = "completed" },
    ];

    if (!converted) {
      var converter = new LegacyItemConverter();
      events = [.. events.Select(e => converter.CanUpcast(e) ? converter.Upcast(e) : e)];
    }

    await pipeline.CommitEventsAsync(conn, streamId, [.. events.Select((e, i) => (i == 0 ? first : Guid.CreateVersion7(_minted.AddSeconds(i)), e))], ct);
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT count(*) FROM wh_perspective_events WHERE event_id = @id AND perspective_name LIKE '%ItemTrailPerspective'", first, ct))
      .IsEqualTo(1L).Because("an event nobody queues reaches no read model until a rebuild");
    var work = await _workIdsAsync(conn, streamId, ct);
    await pipeline.StartAsync(ct);
    await _completionOfAllAsync(pipeline, conn, streamId, work, ct);

    await Assert.That(await _scalarAsync<string>(conn, TRAIL, streamId, ct)).IsEqualTo("SCC").Because("live, in the stream's order");
    await Assert.That(await _scalarAsync<decimal>(conn, "SELECT (data->>'Amount')::numeric FROM wh_per_order WHERE id = @id", streamId, ct))
      .IsEqualTo(7m).Because("another perspective applies what the converter made of this one");
    await Assert.That(await _workIdsAsync(conn, streamId, ct)).IsEmpty().Because("a row with nothing to apply is completed, not leased forever");
    await Assert.That(pipeline.RunnerRewinds.Count).IsEqualTo(0).Because("nothing arrived out of order; the runners logged:\n" + pipeline.RunnerRewinds.Warnings);

    // Rewound from its first event, a converted one.
    await _executeAsync(conn, "UPDATE wh_perspective_cursors SET status = status | 32, rewind_flagged_at = NOW(), rewind_first_flagged_at = NOW(), "
      + "rewind_trigger_event_id = (SELECT event_id FROM wh_event_store WHERE stream_id = @id ORDER BY version LIMIT 1) "
      + "WHERE stream_id = @id AND perspective_name LIKE '%ItemTrailPerspective'", streamId, ct);
    await _executeAsync(conn, "UPDATE wh_per_item_trail__store SET data = jsonb_set(data::jsonb, '{Trail}', '\"to be replaced\"') WHERE id = @id", streamId, ct);
    var again = (Guid)TrackedGuid.New();
    await using (var requeue = conn.CreateCommand()) {
      requeue.CommandText = "INSERT INTO wh_perspective_events (event_work_id, event_id, stream_id, perspective_name, status, attempts, created_at) "
        + "SELECT @work, @event, c.stream_id, c.perspective_name, 0, 0, NOW() FROM wh_perspective_cursors c WHERE c.stream_id = @stream AND c.perspective_name LIKE '%ItemTrailPerspective'";
      requeue.Parameters.AddWithValue("work", again);
      requeue.Parameters.AddWithValue("event", first);
      requeue.Parameters.AddWithValue("stream", streamId);
      await Assert.That(await requeue.ExecuteNonQueryAsync(ct)).IsEqualTo(1);
    }
    await _completionOfAllAsync(pipeline, conn, streamId, [again], ct);
    await Assert.That(await _scalarAsync<string>(conn, TRAIL, streamId, ct)).IsEqualTo("SCC").Because("a rewind folds what the live drain folded");

    await _executeAsync(conn, "DELETE FROM wh_per_item_trail__store WHERE id = @id", streamId, ct);
    var rebuilt = await new PerspectiveRebuilder(pipeline.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance)
      .RebuildInPlaceAsync(TypeNameFormatter.GetPerspectiveName(typeof(ItemTrailPerspective)), ct);
    await Assert.That(rebuilt.Success).IsTrue().Because(rebuilt.Error ?? "");
    await Assert.That(await _scalarAsync<string>(conn, TRAIL, streamId, ct)).IsEqualTo("SCC");
  }

  /// <summary>
  /// Adding a converter changes no perspective, so the compiled associations are the same; the start still has to write them
  /// again, and the step that says whether the schema is current has to say it isn't.
  /// </summary>
  [Test]
  public async Task AddingOnlyAConverter_RegistersTheAssociationsAgainAsync() {
    var ct = CancellationToken.None;
    await using var without = _composePipeline(new RewindCountingLogger(), snapshots: false);
    await using var with = _composePipeline(new RewindCountingLogger(), snapshots: false, new LegacyItemConverter());
    await using var conn = await _openAsync(ct);
    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(serviceProvider: without.Services);
    await Assert.That(await _legacyAssociationsAsync(conn, ct)).IsEqualTo(0L);

    await dbContext.EnsureWhizbangDatabaseInitializedAsync(serviceProvider: with.Services);

    await Assert.That(await _legacyAssociationsAsync(conn, ct)).IsGreaterThanOrEqualTo(2L);
    await Assert.That(dbContext.GetWhizbangSchemaContent(with.Services)["associations:WorkCoordinationDbContext"])
      .IsNotEqualTo(dbContext.GetWhizbangSchemaContent(without.Services)["associations:WorkCoordinationDbContext"]);
  }

  private static async Task<long> _legacyAssociationsAsync(NpgsqlConnection conn, CancellationToken ct) {
    await using var count = conn.CreateCommand();
    count.CommandText = "SELECT count(*) FROM wh_message_associations WHERE message_type = @type AND association_type = 'perspective'";
    count.Parameters.AddWithValue("type", TypeNameFormatter.Format(typeof(LegacyItemEvent)));
    return (long)(await count.ExecuteScalarAsync(ct))!;
  }
}
