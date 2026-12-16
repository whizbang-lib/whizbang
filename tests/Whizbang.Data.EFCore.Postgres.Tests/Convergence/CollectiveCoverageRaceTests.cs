// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The departure and return races of collective coverage (#3028 addendum E.1: H33 to H35, H42), the gate for the
/// lock-free fence (owner decision 2026-12-12, Option C): at departure the record notes the commit-order position P of
/// collective events, and every committed collective at or below P whose apply has not passed the record counts as
/// unfinished for it, applies with no progress record yet included. A batch and a departure or return racing on one record
/// are settled by the ordinary row lock. Each race runs in both orders, fixed by a held row lock and the server's own
/// report of who waits on it. Option C ships only when these converge; Option B (a fence per model and tenant) is the
/// fallback. Written RED in phase 0.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard12")]
public class CollectiveCoverageRaceTests {
  // H33: one apply in flight across the departure (not yet past the record), one committed and never started, and one that
  // already passed it with a false predicate. The first two are pending at return; the third is not re-decided.
  [Test]
  public async Task H33_AppliesInFlightAndUnstartedAtTheDeparture_ArePendingAtReturn_OnePastItIsNotReDecidedAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var away = rows[1];
    var closed = await h.AppendAsync(away, new StampStatusSet(away, "Closed"));
    await h.FoldAsync(away, closed);

    var passed = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(passed);
    var inFlight = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyPartwayAsync(inFlight, batches: 1);
    var unstarted = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope() });

    await h.ArchiveWholeAsync(away);
    await h.ApplyAsync(inFlight);
    await h.ApplyAsync(unstarted);
    await h.ReturnAsync(away, ArchivedStreamRowPolicy.Archive);

    await Assert.That((await h.FieldAsync(away, "Balance"), await h.FieldAsync(away, "Bonus"))).IsEqualTo(("100", "10"))
      .Because("the bonus had not passed the record when it left, so it is caught up at return; the reset passed it, Closed");
    await Assert.That(await h.FieldAsync(away, "Counter")).IsEqualTo("1")
      .Because("committed before the departure with no progress record yet, the count is unfinished for the record");
    await Assert.That(await h.StampsAsync(away, passed)).IsEmpty().Because("the reset's decision on the record stands");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H34: a batch and a departure racing on one record. Batch first: the departure archives the updated, stamped record.
  // Departure first: the batch finds the record gone, and the apply was already recorded as unfinished for it.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task H34_ABatchAndADepartureRacing_EitherOrder_ExactlyOneOutcome_NoLossAsync(bool batchFirst) {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });

    Task first;
    Task second;
    await using (await h.HoldRowAsync(a)) {
      first = batchFirst ? h.ApplyAsync(bonus) : h.ArchiveWholeAsync(a);
      await h.WaitForLockWaitersAsync(1, first);
      second = batchFirst ? h.ArchiveWholeAsync(a) : h.ApplyAsync(bonus);
      await h.WaitForLockWaitersAsync(2, first, second);
    }
    await first;
    await second;
    await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);

    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("10").Because("the bonus reached the record");
    await Assert.That((await h.StampsAsync(a, bonus)).Count).IsEqualTo(1);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H35: a batch and a return racing. Batch first: the batch passed the absent record, so the apply is pending at return.
  // Return first: the batch reaches the record live. No double apply, no miss.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task H35_ABatchAndAReturnRacing_EitherOrder_NoDoubleApply_NoMissAsync(bool batchFirst) {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });

    if (batchFirst) {
      // The return is held on the stream's lifecycle row while the whole apply runs against the absent record.
      await using var connection = new Npgsql.NpgsqlConnection(h.ConnectionString);
      await connection.OpenAsync();
      await using var hold = await connection.BeginTransactionAsync();
      await using (var command = new Npgsql.NpgsqlCommand(
          "SELECT stream_id FROM wh_stream_lifecycle WHERE stream_id = @s FOR UPDATE", connection, hold)) {
        command.Parameters.AddWithValue("s", a);
        await command.ExecuteNonQueryAsync();
      }
      var restore = h.RestoreAsync(a);
      await h.WaitForLockWaitersAsync(1, restore);
      await h.ApplyAsync(bonus);
      await hold.RollbackAsync();
      await restore;
      await h.DrainRewindsAsync();
    } else {
      await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);
      await h.ApplyAsync(bonus);
    }

    await Assert.That((await h.FieldAsync(a, "Balance"), await h.FieldAsync(a, "Bonus"))).IsEqualTo(("0", "10"))
      .Because("the reset caught up, and the bonus reached the record");
    await Assert.That((await h.StampsAsync(a, bonus)).Count).IsEqualTo(1);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H42: the runner soft deletes the record while a Defer batch passes it, in both orders; deferred exactly once.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task H42_TheRunnerSoftDeletingWhileABatchPassesTheRow_EitherOrder_DeferredExactlyOnceAsync(bool batchFirst) {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    var reset = await h.AppendCollectiveAsync(new StampResetDeferDeleted { Scope = CollectiveHarness.Scope(), To = 0m });

    Task first;
    Task second;
    await using (await h.HoldRowAsync(a)) {
      first = batchFirst ? h.ApplyAsync(reset) : h.FoldAsync(a, closed);
      await h.WaitForLockWaitersAsync(1, first);
      second = batchFirst ? h.FoldAsync(a, closed) : h.ApplyAsync(reset);
      await h.WaitForLockWaitersAsync(2, first, second);
    }
    await first;
    await second;
    var whileDeleted = (await h.LivesAsync(a)).Single().Data;
    var reopened = await h.AppendAsync(a, new StampReopened(a));
    await h.FoldAsync(a, reopened);
    await h.DrainRewindsAsync();

    await Assert.That(whileDeleted).Contains(batchFirst ? "\"Balance\": 0" : "\"Balance\": 100")
      .Because(batchFirst ? "the batch reached the record while it was live" : "deleted first, the record deferred the reset");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("0").Because("either way the record holds the reset once");
    await Assert.That((await h.StampsAsync(a, reset)).Count).IsEqualTo(1);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }
}
