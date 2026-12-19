// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #3216, end to end over two real stores, the receiver's real composite expansion, claim loop, perspective worker and
/// generated runner: one handling on the origin emits a stream's creating event, then an ordinary composite of two notes.
/// The origin stores the notes under the ids every receiver derives from the composite; the consumer receives them with
/// no origin position (the composite carries none). The perspective keeps no row for a stream it has not seen created, so a
/// note folded before the creating event is lost. The cause is chosen so the first note's id sorts below the creating
/// event's: placed by its own id, it is replayed before creation.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
public partial class PerspectiveRewindLoopTests {
  private const string LATE_COMPOSITE_TYPE = "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.LateItemNotesAdded, Whizbang.Data.EFCore.Postgres.Tests";

  /// <summary>
  /// The creating event is received and applied, then the composite's notes. No rewind is declared for them, the row holds
  /// both notes, and it still holds both after a rewind of the stream and after a full rebuild of it.
  /// </summary>
  [Test]
  [NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
  public async Task CompositeChildrenWhoseFirstIdSortsBelowCreation_AreKept_LiveThroughARewindAndThroughARebuildAsync() {
    var ct = CancellationToken.None;
    var streamId = (Guid)TrackedGuid.New();
    var rewinds = new RewindCountingLogger();
    await using var pipeline = _composePipeline(rewinds, snapshots: false);
    await using var conn = await _openAsync(ct);
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var scenario = new LateCreatingEventScenario(pipeline, rewinds, conn, h, streamId, Guid.Empty);
    await pipeline.RegisterAsync(conn, ct);
    await _associateLateCreatedItemAsync(conn, ct);

    var createdType = TypeNameFormatter.Format(typeof(LateItemCreatedEvent));
    var notedType = TypeNameFormatter.Format(typeof(LateItemNotedEvent));
    var (created, composite, first, second) = _handlingWhoseFirstNoteSortsBelowCreation(createdType, notedType);
    var options = JsonContextRegistry.CreateCombinedOptions();
    string payload<T>(T @event) => JsonSerializer.Serialize(@event, options.GetTypeInfo(typeof(T)));
    _ = await h.EmitAsync(
      new TwoServiceEmit(streamId, createdType, 0, null, payload(new LateItemCreatedEvent { StreamId = streamId, Name = "item" }), created),
      new TwoServiceEmit(streamId, notedType, 0, null, payload(new LateItemNotedEvent { StreamId = streamId, Text = "first" }), first),
      new TwoServiceEmit(streamId, notedType, 0, null, payload(new LateItemNotedEvent { StreamId = streamId, Text = "second" }), second));

    await Assert.That((await h.DeliverAsync([created], withStreamVersion: true)).Count).IsEqualTo(1);
    await pipeline.StartAsync(ct);
    await _completionOfAllAsync(pipeline, conn, streamId,
      await _releasedWorkIdsAsync(conn, streamId, pipeline.InstanceProvider.InstanceId, ct), ct);
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 0 ").Because("precondition: the creating event made the row");

    await Assert.That((await h.DeliverAsCompositeChildrenAsync(composite, [first, second])).Count).IsEqualTo(2);
    await _completionOfAllAsync(pipeline, conn, streamId,
      await _releasedWorkIdsAsync(conn, streamId, pipeline.InstanceProvider.InstanceId, ct), ct);

    await Assert.That(scenario.Rewinds).IsEqualTo(0)
      .Because("the notes came after the creating event at the origin, and arrived after it: nothing to rewind");
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second").Because("live, both notes are folded");

    await using (var scope = pipeline.Services.CreateAsyncScope()) {
      var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>()
        .GetRunner(_lateCreatedPerspective, scope.ServiceProvider)!;
      _ = await runner.RewindAndRunAsync(streamId, _lateCreatedPerspective, first, ct);
    }
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second")
      .Because("a rewind folds the first note after the creating event, whatever its id");

    await using (var scope = pipeline.Services.CreateAsyncScope()) {
      var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>()
        .GetRunner(_lateCreatedPerspective, scope.ServiceProvider)!;
      _ = await runner.RunRebuildAsync(streamId, _lateCreatedPerspective, ct);
    }
    await Assert.That(await scenario.RowAsync(ct)).IsEqualTo("item 2 second")
      .Because("a full rebuild folds every note after the creating event, whatever its id");
  }

  /// <summary>
  /// One handling's ids, as the origin derives them: the creating event (its first emission) and the composite (its
  /// second), and the composite's two notes as every receiver derives them. The cause is the first, in a fixed sequence,
  /// whose first note sorts below the creating event.
  /// </summary>
  private static (Guid Created, Guid Composite, Guid First, Guid Second) _handlingWhoseFirstNoteSortsBelowCreation(
      string createdType, string notedType) {
    var prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    for (var i = 1; i < 10_000; i++) {
      var cause = Guid.Parse($"{prefix}8000-{i:D12}");
      var created = EmissionIdentity.Derive(cause, "origin", "ItemHandler", createdType, 0);
      var composite = EmissionIdentity.Derive(cause, "origin", "ItemHandler", LATE_COMPOSITE_TYPE, 1);
      var first = CompositeChildIdentity.ForChild(composite, 0, notedType);
      if (string.CompareOrdinal(first.ToString("D"), created.ToString("D")) < 0) {
        return (created, composite, first, CompositeChildIdentity.ForChild(composite, 1, notedType));
      }
    }
    throw new InvalidOperationException("no cause derives a first note below its creating event");
  }

  private static async Task _associateLateCreatedItemAsync(Npgsql.NpgsqlConnection conn, CancellationToken ct) {
    foreach (var eventType in new[] { typeof(LateItemCreatedEvent), typeof(LateItemNotedEvent) }) {
      await using var assoc = conn.CreateCommand();
      assoc.CommandText = """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @eventType, 'perspective', @target, 'rewind-loop-svc', @eventType, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      assoc.Parameters.AddWithValue("eventType", TypeNameFormatter.Format(eventType));
      assoc.Parameters.AddWithValue("target", _lateCreatedPerspective);
      await assoc.ExecuteNonQueryAsync(ct);
    }
  }
}
