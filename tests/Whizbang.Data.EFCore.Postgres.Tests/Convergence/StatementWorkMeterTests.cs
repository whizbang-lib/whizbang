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
/// meter that found nothing would let the cell pass whatever the engine read.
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
