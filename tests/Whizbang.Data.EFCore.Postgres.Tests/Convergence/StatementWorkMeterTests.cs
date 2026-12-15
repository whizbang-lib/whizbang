// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3087: the meter the production-volume cell asserts with (<see cref="StatementWorkMeter"/>) finds a statement that reads
/// a pass over its store's event table in a step, names the step and the statement, and leaves a lookup by key alone. A
/// meter that found nothing would let the cell pass whatever the engine read. The epoch-closing statement is judged against
/// one epoch's fold instead of one lane pass, and every other statement still against the lane pass.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-production-volume-cell</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class StatementWorkMeterTests : EFCoreTestBase {
  private const string SCAN = "/* meter probe: scan */ SELECT count(*) FROM wh_event_store WHERE length(event_type) > 0";
  private const string LOOKUP = "/* meter probe: lookup */ SELECT count(*) FROM wh_event_store WHERE event_id = '00000000-0000-0000-0000-000000000001'::uuid";

  [Test]
  public async Task AStatementReadingTheEventTablePerCall_IsAFinding_NamingItsStep_AndALookupByKeyIsNotAsync() {
    await using var pair = await ConvergencePair.CreateAsync("statement-work-meter", ConnectionString, DbContextOptions,
      [ConvergenceEmit.TypeOf<EntryAppended>()]);
    await TwoServiceHarness.ExecuteAsync(pair.Harness.Consumer, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', 'Probe.Type, Probe', v.version, NOW(), nextval('wh_commit_seq')
      FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, 300)) s
      CROSS JOIN generate_series(1, 10) AS v(version);
      ANALYZE wh_event_store;
      """);
    var probe = new Probe();
    var meter = new StatementWorkMeter();

    _ = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(MaxCycles: 1, Capabilities: [probe, meter]));

    await Assert.That(probe.Step).IsNotNull().Because("precondition: the probe ran inside a step's bracket");
    await Assert.That(meter.Bounds["consumer"]).IsGreaterThan(4L)
      .Because("precondition: the event table spans more pages than a lookup by key reads");
    var scans = meter.Findings.Where(f => f.Statement.Contains("meter probe: scan", StringComparison.Ordinal)).ToList();
    await Assert.That(scans.Count).IsEqualTo(1).Because(string.Join("\n", meter.Findings));
    await Assert.That(scans[0].Step).IsEqualTo(probe.Step).Because("the finding names the step whose bracket the statement ran in");
    await Assert.That(scans[0].Side).IsEqualTo("consumer");
    await Assert.That(scans[0].BuffersPerCall).IsGreaterThanOrEqualTo(scans[0].Bound);
    await Assert.That(meter.Findings.Any(f => f.Statement.Contains("meter probe: lookup", StringComparison.Ordinal))).IsFalse()
      .Because("a lookup by key reads a few pages, however large the table");
  }

  [Test]
  public async Task TheEpochClosingStatement_IsJudgedAgainstOneEpochsFold_AndEveryOtherAgainstOneLanePassAsync() {
    await using var pair = await ConvergencePair.CreateAsync("statement-work-meter-epoch", ConnectionString, DbContextOptions,
      [ConvergenceEmit.TypeOf<EntryAppended>()]);
    await _seedConsumerAsync(pair);
    // A one-position epoch: its fold is the fixed overhead and next to no events, so a statement past it is easy to write.
    await EraFixtures.UseEpochWidthAsync(pair.Harness, 1);
    var probe = new EpochProbe();
    var meter = new StatementWorkMeter();

    _ = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(MaxCycles: 1, Capabilities: [probe, meter]));

    var lanePass = meter.Bounds["consumer"];
    var epochFold = meter.EpochBounds["consumer"];
    await Assert.That(probe.Step).IsNotNull().Because("precondition: the probes ran inside a step's bracket");
    await Assert.That(epochFold).IsGreaterThan(lanePass)
      .Because("precondition: one epoch's fold, its fixed overhead included, is past one lane pass of this small store");
    await Assert.That(epochFold).IsEqualTo(StatementWorkMeter.EPOCH_CLOSING_OVERHEAD + 1)
      .Because("a one-position epoch's fold is its fixed overhead and, rounded up, one buffer: the store holds more "
        + "events than its table and indexes have pages");
    var probes = meter.Findings.Where(f => f.Statement.Contains("epoch probe", StringComparison.Ordinal)).ToList();
    await Assert.That(probes.Any(f => f.Statement.Contains("epoch probe: one pass", StringComparison.Ordinal))).IsFalse()
      .Because("a closing statement that reads one lane pass is within one epoch's fold here: "
        + string.Join("\n", meter.Findings));
    var over = probes.Where(f => f.Statement.Contains("epoch probe: past its epoch", StringComparison.Ordinal)).ToList();
    await Assert.That(over.Count).IsEqualTo(1).Because(string.Join("\n", meter.Findings));
    await Assert.That(over[0].Bound).IsEqualTo(epochFold).Because("the closing statement's bound is one epoch's fold");
    await Assert.That(over[0].BuffersPerCall).IsGreaterThanOrEqualTo(epochFold);
    var plain = meter.Findings.Where(f => f.Statement.Contains("meter probe: scan", StringComparison.Ordinal)).ToList();
    await Assert.That(plain.Count).IsEqualTo(1).Because("any other statement reading one lane pass is still a finding");
    await Assert.That(plain[0].Bound).IsEqualTo(lanePass);
  }

  [Test]
  public async Task TheBound_IsOneEpochsFold_ForTheClosingStatementOnly_RoundedUpPerEventAsync() {
    var store = new StatementWorkMeter.StoreSize("origin", Pages: 2_000, IndexPages: 300, Events: 99_999, EpochWidth: 100_000);

    // 100,000 x 2,300 / 99,999 = 2,300.02..., rounded up to 2,301.
    await Assert.That(StatementWorkMeter.EpochBound(store)).IsEqualTo(2_301L + StatementWorkMeter.EPOCH_CLOSING_OVERHEAD);
    await Assert.That(StatementWorkMeter.BoundFor("SELECT \"public\".close_digest_epochs(NOW(), $1, $2)", store))
      .IsEqualTo(StatementWorkMeter.EpochBound(store));
    await Assert.That(StatementWorkMeter.BoundFor("SELECT \"public\".wh_heal_queued_digest_epochs($1, $2)", store))
      .IsEqualTo(2_000L).Because("every other statement is held to one lane pass");
    await Assert.That(StatementWorkMeter.EpochBound(store with { Events = 0 }))
      .IsEqualTo((100_000L * 2_300) + StatementWorkMeter.EPOCH_CLOSING_OVERHEAD)
      .Because("an empty store is read as holding one event, never divided by zero");
  }

  private static Task _seedConsumerAsync(ConvergencePair pair) =>
    TwoServiceHarness.ExecuteAsync(pair.Harness.Consumer, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', 'Probe.Type, Probe', v.version, NOW(), nextval('wh_commit_seq')
      FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, 300)) s
      CROSS JOIN generate_series(1, 10) AS v(version);
      ANALYZE wh_event_store;
      """);

  /// <summary>Runs, once, after the first step of the first cycle: a closing statement reading one lane pass, one reading
  /// past its epoch's fold (as many passes as the fold has lane passes, and two more), and a plain lane pass.</summary>
  private sealed class EpochProbe : ConvergenceCapability {
    public override string Name => "meter-epoch-probe";

    public string? Step { get; private set; }

    public override async Task AfterStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
      if (Step is not null) {
        return;
      }
      Step = step.Name;
      await using var connection = new NpgsqlConnection(pair.Harness.Consumer.ConnectionString);
      await connection.OpenAsync();
      long pages;
      await using (var size = new NpgsqlCommand(
        "SELECT pg_relation_size('wh_event_store') / current_setting('block_size')::bigint", connection)) {
        pages = (long)(await size.ExecuteScalarAsync())!;
      }
      var passes = (StatementWorkMeter.EPOCH_CLOSING_OVERHEAD / Math.Max(pages, 1)) + 3;
      foreach (var sql in new[] {
        "/* epoch probe: one pass, close_digest_epochs( */ SELECT count(event_id) FROM wh_event_store WHERE length(event_type) > 0",
        $"/* epoch probe: past its epoch, close_digest_epochs( */ SELECT count(*) FROM generate_series(1, {passes}) g, "
          + "LATERAL (SELECT count(*) AS n FROM wh_event_store es WHERE length(es.event_type) > g.g - 1000) x WHERE x.n >= 0",
        SCAN,
      }) {
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteScalarAsync();
      }
    }
  }

  /// <summary>Runs both probe statements on the consumer once, after the first step of the first cycle and before the
  /// meter closes that step's bracket (the runner calls the capabilities in order).</summary>
  private sealed class Probe : ConvergenceCapability {
    public override string Name => "meter-probe";

    public string? Step { get; private set; }

    public override async Task AfterStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
      if (Step is not null) {
        return;
      }
      Step = step.Name;
      await using var connection = new NpgsqlConnection(pair.Harness.Consumer.ConnectionString);
      await connection.OpenAsync();
      foreach (var sql in new[] { SCAN, LOOKUP }) {
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteScalarAsync();
      }
    }
  }
}
