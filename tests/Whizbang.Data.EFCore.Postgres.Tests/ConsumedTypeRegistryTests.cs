// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Stream-integrity Phase S: the consumed-type registry — first-boot registrations land as
/// Baseline (nothing existed to miss), later additions as Pending (an expansion), registration is
/// idempotent (never demotes an existing row), and only Pending rows transition to Requested.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/086_ConsumedTypeRegistry.sql</code-under-test>
[Category("Integration")]
[NotInParallel("ConsumedTypeRegistry")]
[Category("Shard3")]
public class ConsumedTypeRegistryTests : EFCoreTestBase {

  private static IWorkCoordinator _coordinator(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  [Test]
  public async Task Register_BaselineThenExpansion_TracksStatusesAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    // First boot: the whole catalog registers as Baseline.
    await coordinator.RegisterConsumedTypesAsync(["Contracts.TypeA", "Contracts.TypeB"], asBaseline: true);
    var afterFirstBoot = await coordinator.GetConsumedTypeRegistrationsAsync();
    await Assert.That(afterFirstBoot.Count).IsEqualTo(2);
    await Assert.That(afterFirstBoot.All(r => r.Status == ConsumedTypeBackfillStatus.Baseline)).IsTrue()
      .Because("first-boot registration means nothing existed to miss — no backfill.");

    // A later boot adds a type: an EXPANSION registers as Pending. Re-registering existing types
    // must never demote them (idempotent ON CONFLICT DO NOTHING).
    await coordinator.RegisterConsumedTypesAsync(["Contracts.TypeA", "Contracts.TypeC"], asBaseline: false);
    var afterExpansion = (await coordinator.GetConsumedTypeRegistrationsAsync()).ToDictionary(r => r.EventType, r => r.Status);
    await Assert.That(afterExpansion["Contracts.TypeA"]).IsEqualTo(ConsumedTypeBackfillStatus.Baseline)
      .Because("an already-registered type is untouched — registration never demotes or re-pends.");
    await Assert.That(afterExpansion["Contracts.TypeC"]).IsEqualTo(ConsumedTypeBackfillStatus.Pending)
      .Because("a type appearing on a later boot is an expansion — history exists this service never received.");

    // Requesting the backfill transitions ONLY Pending rows.
    await coordinator.MarkConsumedTypeBackfillRequestedAsync(["Contracts.TypeA", "Contracts.TypeC"]);
    var afterRequest = (await coordinator.GetConsumedTypeRegistrationsAsync()).ToDictionary(r => r.EventType, r => r.Status);
    await Assert.That(afterRequest["Contracts.TypeC"]).IsEqualTo(ConsumedTypeBackfillStatus.Requested);
    await Assert.That(afterRequest["Contracts.TypeA"]).IsEqualTo(ConsumedTypeBackfillStatus.Baseline)
      .Because("Baseline rows never backfill — only Pending transitions to Requested.");
  }

  /// <summary>
  /// A name asked for again goes back to Pending, and a backfill it already finished is cleared so the next one runs from
  /// the start; one asked for since the given time is left alone, so two instances starting together ask once.
  /// </summary>
  [Test]
  public async Task Requeue_MakesATypePendingAgain_UnlessItWasRequestedSinceAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    await coordinator.RegisterConsumedTypesAsync(["Legacy.TypeA"], asBaseline: true);
    await coordinator.EnqueueSubscriptionBackfillsAsync([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, "Legacy.TypeA, Legacy")]);
    await ctx.Database.ExecuteSqlRawAsync("UPDATE wh_subscription_backfills SET completed_at = NOW()");
    var seen = (await coordinator.GetConsumedTypeRegistrationsAsync()).Single();

    await coordinator.RequeueConsumedTypeBackfillAsync("Legacy.TypeA", seen.FirstSeenAt!.Value.AddDays(1));
    var requeued = (await coordinator.GetConsumedTypeRegistrationsAsync()).Single();
    var leftover = await coordinator.GetSubscriptionBackfillsAsync();
    await coordinator.MarkConsumedTypeBackfillRequestedAsync(["Legacy.TypeA"]);
    var requested = (await coordinator.GetConsumedTypeRegistrationsAsync()).Single();
    await coordinator.RequeueConsumedTypeBackfillAsync("Legacy.TypeA", seen.FirstSeenAt.Value);
    var again = (await coordinator.GetConsumedTypeRegistrationsAsync()).Single();

    await Assert.That(seen.BackfillRequestedAt.HasValue).IsFalse();
    await Assert.That(requeued.Status).IsEqualTo(ConsumedTypeBackfillStatus.Pending);
    await Assert.That(leftover).IsEmpty();
    await Assert.That(requested.BackfillRequestedAt.HasValue).IsTrue();
    await Assert.That(again.Status).IsEqualTo(ConsumedTypeBackfillStatus.Requested);
  }

  /// <summary>#3375: a new name waits while it can't be asked for, and is settled once it was. What is registered otherwise stays as it is.</summary>
  [Test]
  public async Task ANewNameOfAConsumedType_WaitsUntilItIsAskedFor_AndNoOtherStatusChangesAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    await coordinator.RegisterConsumedTypesAsync(["Legacy.Expanded"], asBaseline: false);
    async Task<string> statesAsync() => string.Join(", ", (await coordinator.GetConsumedTypeRegistrationsAsync()).OrderBy(r => r.EventType, StringComparer.Ordinal).Select(r => $"{r.EventType} {r.Status}"));

    await coordinator.RegisterRenamedConsumedTypesAsync(["New.Name", "Legacy.Expanded"], areAskedFor: false);
    await Assert.That(await statesAsync()).IsEqualTo("Legacy.Expanded Pending, New.Name RenamePending");

    await coordinator.RegisterRenamedConsumedTypesAsync(["New.Name", "Legacy.Expanded", "Other.Name"], areAskedFor: true);
    await Assert.That(await statesAsync()).IsEqualTo("Legacy.Expanded Pending, New.Name Baseline, Other.Name Baseline");

    await coordinator.RegisterRenamedConsumedTypesAsync(["New.Name"], areAskedFor: false);
    await Assert.That(await statesAsync()).IsEqualTo("Legacy.Expanded Pending, New.Name Baseline, Other.Name Baseline");
    await coordinator.RegisterRenamedConsumedTypesAsync([], areAskedFor: true);
  }

  /// <summary>
  /// #3375: two instances that learn one name ask at once. The second waits for the first's rows, is none the worse for them, and
  /// leaves one request and a settled name.
  /// </summary>
  [Test]
  public async Task TwoInstancesThatLearnANameAtOnce_AskOnce_AndBothGoOnAsync() {
    await using var first = CreateDbContext();
    await using var second = CreateDbContext();
    async Task askAsync(WorkCoordinationDbContext ctx) {
      await _coordinator(ctx).EnqueueSubscriptionBackfillsAsync([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, "New.Name, Shop")]);
      await _coordinator(ctx).RegisterRenamedConsumedTypesAsync(["New.Name"], areAskedFor: true);
    }

    await using (var transaction = await first.Database.BeginTransactionAsync()) {
      await first.Database.ExecuteSqlRawAsync(
        "INSERT INTO wh_subscription_backfills (backfill_id, owner_service_id, owner_service_name, event_type) VALUES ({0}, {1}, '', 'New.Name, Shop')", Guid.CreateVersion7(), Guid.Empty);
      await first.Database.ExecuteSqlRawAsync("INSERT INTO wh_consumed_types (event_type, backfill_status) VALUES ('New.Name', 0)");
      var asking = askAsync(second);
      await transaction.CommitAsync();
      await asking;
    }

    await Assert.That((await _coordinator(first).GetSubscriptionBackfillsAsync()).Count).IsEqualTo(1);
    await Assert.That((await _coordinator(first).GetConsumedTypeRegistrationsAsync()).Single().Status).IsEqualTo(ConsumedTypeBackfillStatus.Baseline);
  }
}
