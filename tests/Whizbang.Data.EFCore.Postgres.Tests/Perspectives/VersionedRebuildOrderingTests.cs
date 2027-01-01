// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A rebuild of a versioned model (<see cref="IVersionedApplyTarget"/>) whose stream was appended out of event-id
/// order still writes the row it folded (#1819), through the rebuilder, the generated runner and the real store.
/// </summary>
/// <remarks>
/// Version 1 holds the event with the LATER event id and version 2 the one with the EARLIER id: the second event was
/// minted first and appended second. The stored row is the one a live apply of version 1 leaves, stamped with the
/// later id and no commit sequence. The rebuild folds from an empty model in version order and ends on version 2, so
/// its write carries the earlier id. Ordering that write on the event id refused it, and the rebuild reported the
/// stream as folded but left unchanged. A rebuild re-derives the row from every event, so the event id of its last
/// event says nothing about whether the row moved past it; a stale read is refused on the row version instead.
/// </remarks>
/// <docs>fundamentals/perspectives/versioned-apply</docs>
[Category("Integration")]
[Category("Shard1")]
public class VersionedRebuildOrderingTests : EFCoreTestBase {
  private const string PERSPECTIVE_NAME = "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.ItemProgressPerspective";
  private const string TABLE = "wh_per_item_progress__store";

  [Test]
  public async Task RebuildStreamsAsync_VersionedModelWithEventsAppendedOutOfIdOrder_WritesTheFoldedRowAsync() {
    var streamId = Guid.CreateVersion7();
    // Fixed instants: only their order matters, and a fixed clock keeps the ids deterministic.
    var minted = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    var earlier = Guid.CreateVersion7(minted);
    var later = Guid.CreateVersion7(minted.AddSeconds(1));
    await using var sp = _buildServices();

    await using (var appendScope = sp.CreateAsyncScope()) {
      var eventStore = appendScope.ServiceProvider.GetRequiredService<IEventStore>();
      await eventStore.AppendAsync(streamId, _envelope(later, new ItemProgressStartedEvent { StreamId = streamId }));
      await eventStore.AppendAsync(streamId, _envelope(earlier, new ItemProgressCompletedEvent { StreamId = streamId }));
    }
    await using (var seed = CreateDbContext()) {
      var then = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc);
      seed.Set<PerspectiveRow<ItemProgress>>().Add(new PerspectiveRow<ItemProgress> {
        Id = streamId,
        Data = new ItemProgress { Id = streamId, Started = true, Attempts = 1, Completed = false },
        Metadata = new PerspectiveMetadata {
          EventId = later.ToString("D"),
          EventType = typeof(ItemProgressStartedEvent).FullName!,
          CommitSequence = null,
          Timestamp = then
        },
        Scope = new PerspectiveScope(),
        CreatedAt = then,
        UpdatedAt = then,
        Version = 1
      });
      _ = await seed.SaveChangesAsync();
    }

    var result = await sp.GetRequiredService<IPerspectiveRebuilder>()
        .RebuildStreamsAsync(PERSPECTIVE_NAME, [streamId], CancellationToken.None);

    await using var verify = CreateDbContext();
    var row = await verify.Set<PerspectiveRow<ItemProgress>>().AsNoTracking().SingleAsync(r => r.Id == streamId);
    await Assert.That(result.Success).IsTrue().Because($"the rebuild must report success ({result.Error})");
    await Assert.That(result.StreamsProcessed).IsEqualTo(1);
    await Assert.That(row.Data.Started).IsTrue();
    await Assert.That(row.Data.Attempts).IsEqualTo(1).Because("the rebuild folds from an empty model, not on top of the row");
    await Assert.That(row.Data.Completed).IsTrue()
      .Because("the rebuild folded both events and its write must land, whatever order their event ids sort in");
    await Assert.That(row.Metadata.EventId).IsEqualTo(earlier.ToString("D"))
      .Because("the row records the last event the rebuild folded by stream version");
  }

  /// <summary>
  /// #3153: a rewind of a versioned model writes the row stamped at its last event in the stream's order, not at the
  /// highest id it replayed. Version 1 holds the later id and version 2 the earlier one; the row is stamped at version 2,
  /// as the live apply of it leaves the row, but has lost that event's fold. The rewind folds both and its write must land
  /// at version 2: stamped at the higher id (version 1) it named a position below the row's, which a write ordered by the
  /// stream refuses, and the correction was lost.
  /// </summary>
  [Test]
  public async Task RewindAndRunAsync_VersionedModelWithEventsAppendedOutOfIdOrder_StampsTheRowAtItsLastEventByVersionAsync() {
    var streamId = Guid.CreateVersion7();
    var minted = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    var earlier = Guid.CreateVersion7(minted);
    var later = Guid.CreateVersion7(minted.AddSeconds(1));
    await using var sp = _buildServices();

    await using (var appendScope = sp.CreateAsyncScope()) {
      var eventStore = appendScope.ServiceProvider.GetRequiredService<IEventStore>();
      await eventStore.AppendAsync(streamId, _envelope(later, new ItemProgressStartedEvent { StreamId = streamId }));
      await eventStore.AppendAsync(streamId, _envelope(earlier, new ItemProgressCompletedEvent { StreamId = streamId }));
    }
    await using (var seed = CreateDbContext()) {
      var then = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc);
      seed.Set<PerspectiveRow<ItemProgress>>().Add(new PerspectiveRow<ItemProgress> {
        Id = streamId,
        // The row stamped at version 2 that lost its fold: Completed is missing.
        Data = new ItemProgress { Id = streamId, Started = true, Attempts = 1, Completed = false },
        Metadata = new PerspectiveMetadata {
          EventId = earlier.ToString("D"),
          EventType = typeof(ItemProgressCompletedEvent).FullName!,
          CommitSequence = null,
          Timestamp = then
        },
        Scope = new PerspectiveScope(),
        CreatedAt = then,
        UpdatedAt = then,
        Version = 1
      });
      _ = await seed.SaveChangesAsync();
    }

    PerspectiveCursorCompletion completion;
    await using (var rewindScope = sp.CreateAsyncScope()) {
      var runner = sp.GetRequiredService<IPerspectiveRunnerRegistry>().GetRunner(PERSPECTIVE_NAME, rewindScope.ServiceProvider)!;
      completion = await runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, earlier, CancellationToken.None);
    }

    await using var verify = CreateDbContext();
    var row = await verify.Set<PerspectiveRow<ItemProgress>>().AsNoTracking().SingleAsync(r => r.Id == streamId);
    await Assert.That(row.Metadata.EventId).IsEqualTo(earlier.ToString("D"))
      .Because("the row is stamped at its last event by stream version, never at the highest id the replay read");
    await Assert.That(completion.RowChanged).IsTrue().Because("the rewind's correction is written");
    await Assert.That(row.Data.Completed).IsTrue();
    await Assert.That(row.Data.Attempts).IsEqualTo(1);
  }

  private static MessageEnvelope<TEvent> _envelope<TEvent>(Guid id, TEvent payload) where TEvent : IEvent => new() {
    MessageId = MessageId.From(id),
    Payload = payload,
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    Hops = []
  };

  private ServiceProvider _buildServices() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped<WorkCoordinationDbContext>(_ => new WorkCoordinationDbContext(DbContextOptions));
    services.AddScoped<DbContext>(sp => sp.GetRequiredService<WorkCoordinationDbContext>());
    services.AddScoped<IEventStore>(sp =>
        new EFCoreEventStore<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddScoped<IEventStoreQuery>(sp =>
        new EFCoreFilterableEventStoreQuery(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddScoped<IPerspectiveStore<ItemProgress>>(sp =>
        new EFCorePostgresPerspectiveStore<ItemProgress>(sp.GetRequiredService<WorkCoordinationDbContext>(), TABLE));
    services.AddScoped<ItemProgressPerspective>();

    // Located by name so this file compiles before the generator has produced output, as the other rebuild tests do.
    var asm = typeof(VersionedRebuildOrderingTests).Assembly;
    services.AddScoped(asm.GetTypes().Single(t => t.Name == "ItemProgressPerspectiveRunner"));
    var registryType = asm.GetTypes().Single(t => t.Name == "PerspectiveRunnerRegistry" &&
        t.Namespace == "Whizbang.Data.EFCore.Postgres.Tests.Generated");
    services.AddSingleton(typeof(IPerspectiveRunnerRegistry), registryType);

    services.AddScoped<IPerspectiveCheckpointCompleter>(sp =>
        new EFCorePostgresPerspectiveCheckpointCompleter(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddSingleton<IPerspectiveRebuilder, PerspectiveRebuilder>();
    return services.BuildServiceProvider();
  }
}
