// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3087, #3068: a maintenance step that throws in every cycle is a liveness finding. The maintenance worker isolates a
/// failing step, so a deployed service keeps running every other step while one fails for good; the harness let the
/// exception end the run instead, so a step whose statement always failed (the placed-child re-ask past the command
/// timeout, #3068) never showed as a pair that stops making progress. The runner now runs every step as the worker does:
/// a step that throws is recorded and the cycle goes on, and a step that throws in two consecutive cycles is
/// <see cref="LivenessFinding.MaintenanceStepFailed"/>, named in the report. A step that fails once and then succeeds is
/// no finding, as one transient failure is none in a deployed service.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#liveness-findings</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceStepFailureTests : EFCoreTestBase {
  private const string STEP = "consumer: doubled digest bucket repair";

  [Test]
  public async Task AStepThatFailsEveryCycle_IsALivenessFinding_AndTheOtherStepsStillRunAsync() {
    await using var pair = await _pairAsync("step-fails-every-cycle");
    var failing = new FailingStatement(failCycles: int.MaxValue);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(MaxCycles: 6, Capabilities: [failing]));

    await Assert.That(failing.Failures).IsGreaterThanOrEqualTo(2).Because("precondition: the step failed in consecutive cycles");
    await Assert.That(result.Verdict.Liveness & LivenessFinding.MaintenanceStepFailed).IsEqualTo(LivenessFinding.MaintenanceStepFailed)
      .Because($"a step that throws every cycle never does its work\n{result.Report}");
    await Assert.That(result.Report).Contains(STEP).Because("the report names the step and what it threw");
    await Assert.That(result.Report).Contains("the statement fails as one past the command timeout does");
    await Assert.That(result.Verdict.Outcome).IsEqualTo(ConvergenceOutcome.Sealed)
      .Because("every other step still ran: the pair sealed as it would without the failing step");
  }

  [Test]
  public async Task AStepThatFailsOnce_ThenSucceeds_IsNoFindingAsync() {
    await using var pair = await _pairAsync("step-fails-once");
    var failing = new FailingStatement(failCycles: 1);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(MaxCycles: 6, Capabilities: [failing]));

    await Assert.That(failing.Failures).IsEqualTo(1).Because("precondition: the step failed in the first cycle only");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"one failure the next cycle recovers from is no finding\n{result.Report}");
  }

  private async Task<ConvergencePair> _pairAsync(string name) {
    var pair = await ConvergencePair.CreateAsync(name, ConnectionString, DbContextOptions, [ConvergenceEmit.TypeOf<EntryAppended>()]);
    var stream = TrackedGuid.New().Value;
    var emitted = await pair.Harness.EmitAsync([.. Enumerable.Range(1, 3).Select(n => ConvergenceEmit.Of(stream, new EntryAppended(stream, n)))]);
    _ = await pair.Harness.DeliverAsync(emitted, withStreamVersion: true);
    return pair;
  }

  /// <summary>
  /// Makes the consumer's doubled-bucket repair throw in its first <c>failCycles</c> cycles: the statement it reads last is
  /// replaced, for the step only, by one that raises as a statement past the command timeout does.
  /// </summary>
  private sealed class FailingStatement(int failCycles) : ConvergenceCapability {
    private string? _definition;

    public override string Name => "failing-statement";

    public int Failures { get; private set; }

    public override async Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
      if (step.Name == STEP && cycle <= failCycles) {
        if (_definition is null) {
          await using var conn = new NpgsqlConnection(pair.Harness.Consumer.ConnectionString);
          await conn.OpenAsync();
          await using var read = new NpgsqlCommand("SELECT pg_get_functiondef('wh_doubled_digest_bucket_counts'::regproc)", conn);
          _definition = (string)(await read.ExecuteScalarAsync())!;
        }
        await TwoServiceHarness.ExecuteAsync(pair.Harness.Consumer, """
          CREATE OR REPLACE FUNCTION wh_doubled_digest_bucket_counts()
          RETURNS TABLE(pending BIGINT, refused BIGINT, scan_done BOOLEAN, unwalked BIGINT) AS $$
          BEGIN
            RAISE EXCEPTION 'the statement fails as one past the command timeout does' USING ERRCODE = '57014';
          END;
          $$ LANGUAGE plpgsql;
          """);
        Failures++;
      }
      return true;
    }

    public override async Task AfterStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
      if (step.Name == STEP && _definition is not null) {
        await TwoServiceHarness.ExecuteAsync(pair.Harness.Consumer, _definition);
      }
    }
  }
}
