// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>What replays held at once hold of their tenant's collectives, through the driver's store and registration.</summary>
/// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveReplayEvents.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard7")]
public class CollectiveReplaysHeldTests {
  // Replays of one tenant's records held at once, read through the driver's own store and registration, hold one copy of
  // each collective between them. The collectives were applied before stamping, so every replay folds every one.
  [Test]
  public async Task ReplaysHeldAtOnce_ThroughTheDriversStore_HoldOneCopyOfEachCollectiveAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    for (var i = 1; i <= 4; i++) {
      await h.ApplyAsync(await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope(), Value = i, Mark = $"m{i}" }));
    }

    var held = new List<MessageEnvelope<IEvent>>();
    foreach (var row in rows) {
      await using var scope = h.Services.CreateAsyncScope();
      held.AddRange(await scope.ServiceProvider.GetRequiredService<ICollectiveReplayApplier>().InterleaveAfterAsync(
        typeof(StampAccount), [], new CollectiveReplayStart(CollectiveHarness.TENANT) { RowId = row, StampMark = 0 }, CancellationToken.None));
    }

    await Assert.That(held.Count).IsEqualTo(12).Because("the control: each of the three replays folds all four");
    await Assert.That(held.Select(static e => e.Payload).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(4);
  }
}
