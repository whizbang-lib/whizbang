// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The live stamp a collective apply writes (#3028, phase 1): one stamp per record the batch statement updates, in that
/// statement, anchored to the record's last folded event; the apply record keeps the options it resolved and the
/// fingerprints of what it ran; the cohort predicate is evaluated on the record version the setters land on (D3); and an
/// apply stamps only when it was created with the stamping gate open, and stops stamping when an earlier release moved it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1352_ACollectiveApplyStampsTheRecordsItReaches.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveApplyProgress.cs</code-under-test>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveStampingSqlTests {
  [Test]
  public async Task AFreshDatabase_StartsWithStampingInForceAsync() {
    await using var h = await CollectiveHarness.CreateAsync();

    await Assert.That(await h.ScalarAsync<bool>("SELECT _wh_collective_stamping_in_force()")).IsTrue()
      .Because("no earlier release can be live in a database no instance had registered in");
  }

  [Test]
  public async Task AModelKey_IsRegisteredOnce_AndKeptAsync() {
    await using var h = await CollectiveHarness.CreateAsync();

    var first = await h.ScalarAsync<int>("SELECT wh_collective_model_key('Model.A')");
    var again = await h.ScalarAsync<int>("SELECT wh_collective_model_key('Model.A')");
    var other = await h.ScalarAsync<int>("SELECT wh_collective_model_key('Model.B')");

    await Assert.That(again).IsEqualTo(first);
    await Assert.That(other).IsNotEqualTo(first);
    // The harness registers its own models when it starts, as a host does; these two are the ones named here.
    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_collective_models WHERE model_name IN ('Model.A', 'Model.B')"))
      .IsEqualTo(2L);
  }

  [Test]
  public async Task ABatch_StampsEachRecordItUpdates_AnchoredAtTheRecordsLastFoldedEventAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var (b, other) = await h.OpenCreditedAsync(5m);
    await h.FoldAsync(a, events);
    await h.FoldAsync(b, other);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });

    await h.ApplyAsync(reset);

    var stampA = await h.StampsAsync(a, reset);
    var stampB = await h.StampsAsync(b, reset);
    await Assert.That(CollectiveHarness.Anchors(stampA)).IsEquivalentTo(new[] { events[^1] });
    await Assert.That(CollectiveHarness.Anchors(stampB)).IsEquivalentTo(new[] { other[^1] });
    await Assert.That(await h.ScalarAsync<long>(
        "SELECT anchor_commit_sequence FROM wh_collective_stamps WHERE row_id = @r", ("r", a)))
      .IsEqualTo(await h.ScalarAsync<long>("SELECT commit_sequence FROM wh_event_store WHERE event_id = @e", ("e", events[^1])))
      .Because("the anchor's commit sequence is the one the record's metadata recorded");
    await Assert.That(await h.ApplyRecordAsync(reset, "stamped")).IsEqualTo("true");
  }

  [Test]
  public async Task AnApply_RecordsItsResolvedOptions_TheirCoverage_AndTheFingerprintsOfWhatItRanAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });

    await h.ApplyAsync(reset);

    await Assert.That(await h.ApplyRecordAsync(reset, "options")).IsEqualTo(
      """{"v": 1, "BatchSize": 1000, "EvictedRows": "Defer", "ArchivedRows": "Defer", "SoftDeletedRows": "Apply", "StatementTimeoutSeconds": null}""");
    await Assert.That(await h.ApplyRecordAsync(reset, "coverage")).IsEqualTo(((short)(1 | (2 << 2) | (2 << 4))).ToString(
      System.Globalization.CultureInfo.InvariantCulture));
    await Assert.That(await h.ApplyRecordAsync(reset, "tenant")).IsEqualTo(CollectiveHarness.TENANT);
    foreach (var column in new[] { "options_fp", "predicate_fp", "setters_fp" }) {
      await Assert.That(await h.ScalarAsync<int>($"SELECT length({column}) FROM wh_collective_apply_progress WHERE event_id = @e", ("e", reset)))
        .IsEqualTo(32).Because($"{column} is a SHA-256");
    }
    await Assert.That(await h.ScalarAsync<string>(
        "SELECT m.model_name FROM wh_collective_apply_progress p JOIN wh_collective_models m ON m.model_key = p.model_key WHERE p.event_id = @e",
        ("e", reset)))
      .IsEqualTo(Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(StampAccount)));
  }

  [Test]
  public async Task AnApplyCreatedWhileTheGateIsClosed_NeverStamps_EvenOnceItOpensAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");

    await h.ApplyPartwayAsync(reset, batches: 1);
    await h.ExecuteAsync("INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('collective_stamping', '1', 'integer')");
    await h.ApplyAsync(reset);

    await Assert.That(await h.StampsAsync(rows[0])).IsEmpty();
    await Assert.That(await h.StampsAsync(rows[1])).IsEmpty()
      .Because("an apply stamps only if its record was created stamped");
    await Assert.That(await h.ApplyRecordAsync(reset, "stamped")).IsEqualTo("false");
  }

  [Test]
  public async Task ABatchAnEarlierReleaseRan_MarksTheApplyUnstamped_AndItStopsStampingAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });

    await h.ApplyPartwayAsync(reset, batches: 1);
    // The earlier release's batch moves the record past the second row without stamping it.
    await h.ExecuteAsync("UPDATE wh_collective_apply_progress SET through_id = @r WHERE event_id = @e", ("r", rows[1]), ("e", reset));
    await h.ApplyAsync(reset);

    await Assert.That((await h.StampsAsync(rows[0])).Count).IsEqualTo(1).Because("the first batch stamped");
    await Assert.That(await h.StampsAsync(rows[2])).IsEmpty().Because("after the gap the apply stamps nothing more");
    await Assert.That(await h.ApplyRecordAsync(reset, "stamped")).IsEqualTo("false")
      .Because("a gap between through_id and stamped_through_id marks the apply partial, legacy as a whole");
  }

  // D3: the cohort predicate is repeated in the update's own WHERE, so a batch that waited on a record re-checks it on the
  // version its setters would land on.
  [Test]
  public async Task ABatchThatWaitedOnARecordThatStoppedMatching_DoesNotApplyToItAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });

    await using var connection = new NpgsqlConnection(h.ConnectionString);
    await connection.OpenAsync();
    await using var closing = await connection.BeginTransactionAsync();
    await using (var command = new NpgsqlCommand(
        $"UPDATE {h.AccountTable} SET data = jsonb_set(data, '{{Status}}', '\"Closed\"') WHERE id = @a", connection, closing)) {
      command.Parameters.AddWithValue("a", a);
      await command.ExecuteNonQueryAsync();
    }
    var applying = h.ApplyAsync(reset);
    await h.WaitForLockWaitersAsync(1, applying);
    await closing.CommitAsync();
    await applying;

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("100")
      .Because("the record was Closed on the version the reset would have landed on");
    await Assert.That(await h.StampsAsync(a)).IsEmpty();
  }
}
