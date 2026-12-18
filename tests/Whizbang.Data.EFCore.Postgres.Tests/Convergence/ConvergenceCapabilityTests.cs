// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Versioning;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Each capability of the convergence harness (#3010) does what it says on a pair that converges without it, and the
/// matrix runs every capability by a slice of its own (<see cref="ConvergenceMatrixSlice"/>), each a class on a shard of
/// its own.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#capabilities</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceCapabilityTests : EFCoreTestBase {
  [Test]
  public async Task TheMatrix_RunsEveryCapability_ByATestOfItsOwnAsync() {
    var slices = typeof(ConvergenceMatrixSlice).Assembly.GetTypes()
      .Where(t => t.IsSubclassOf(typeof(ConvergenceMatrixSlice)) && !t.IsAbstract)
      .SelectMany(t => t.GetMethods().Where(m => m.DeclaringType == t && m.Name.StartsWith("EachShape_With", StringComparison.Ordinal)))
      .ToList();

    await Assert.That(slices.Count).IsEqualTo(ConvergenceCapabilities.All.Count)
      .Because("every capability in ConvergenceCapabilities.All has its own test over the shapes");
    await Assert.That(slices.Select(m => m.DeclaringType).Distinct().Count()).IsEqualTo(slices.Count)
      .Because("each slice of the matrix is a class of its own, so it can run on a shard of its own");
  }

  // ----- the seal-behind rule judges a cycle only once its audit could have seen the stores clear -----

  [Test]
  public async Task SealBehind_TheCycleABlockerClears_IsNotLag_BecauseThatCyclesAuditRanBeforeItClearedAsync() {
    // The timeline of legacy-children-beside-a-duplicate-not-yet-excluded under live traffic: the duplicate's blockers clear
    // in cycle 5 (its third unknown answer), and the audit of that cycle ran before they did.
    (int Cycle, long Seal, long Sealable, int Blockers)[] timeline =
      [(1, 20, 40, 3), (2, 20, 50, 3), (3, 20, 60, 2), (4, 20, 70, 2), (5, 20, 90, 0)];

    var lagging = LiveTraffic.LaggingCycles(timeline);

    await Assert.That(lagging).IsEmpty()
      .Because("a seal can move only on the audit after its last blocker clears; the cycle it clears in is not the traffic's lag");
  }

  [Test]
  public async Task SealBehind_ACycleAfterACycleWithNothingToExplainIt_IsLagAsync() {
    (int Cycle, long Seal, long Sealable, int Blockers)[] timeline =
      [(1, 20, 40, 3), (2, 20, 50, 0), (3, 20, 60, 0), (4, 70, 70, 0), (5, 70, 90, 0)];

    var lagging = LiveTraffic.LaggingCycles(timeline);

    await Assert.That(lagging.Select(t => t.Cycle).ToList()).IsEquivalentTo([3, 5])
      .Because("from the third cycle, a seal short of the head after a whole cycle with nothing to explain it is the traffic's");
  }

  // ----- each capability does what it says, on a pair that converges without it -----

  [Test]
  public async Task LiveTraffic_WritesAndDeliversEachCycle_AndThePairStillConvergesAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var traffic = new LiveTraffic(new LiveTrafficOptions(Cycles: 3, OriginEventsPerCycle: 10, ConsumerEventsPerCycle: 2));

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [traffic]));

    await Assert.That(traffic.Live.Count).IsGreaterThanOrEqualTo(30).Because("ten events or more a cycle for three cycles");
    foreach (var id in traffic.Live) {
      await Assert.That(await pair.Harness.ConsumerHoldsAsync(id)).IsTrue().Because($"live event {id} was delivered as it was written");
    }
    await Assert.That(await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
        "SELECT count(*) FROM wh_event_store WHERE event_type = @t AND origin_service_id IS NULL",
        ("t", ConvergenceEmit.TypeOf<ConsumerLocal.LocalNoteRecorded>()))).IsEqualTo(6L)
      .Because("the consumer wrote two events of its own a cycle");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  [Test]
  public async Task LiveTraffic_TheSameSeed_WritesTheSameTrafficAsync() {
    var written = new List<IReadOnlyList<string>>();
    for (var run = 0; run < 2; run++) {
      await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
      var traffic = new LiveTraffic(new LiveTrafficOptions(Cycles: 2, ConsumerEventsPerCycle: 0, Tenants: ["t1", "t2", null]));
      _ = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(MaxCycles: 1, Capabilities: [traffic]));
      written.Add(traffic.Written);
    }
    await Assert.That(written[0].Count).IsGreaterThan(0);
    await Assert.That(string.Join("|", written[1])).IsEqualTo(string.Join("|", written[0]))
      .Because("one seed writes one traffic: the same kinds of stream and tenants, in order");
  }

  [Test]
  public async Task Restarts_RestartEachSideMidAuditAndMidRepair_AndThePairStillConvergesAsync() {
    await using var pair = await _baseWithAGapAsync();
    var restarts = new Restarts(lose: false);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [restarts]));

    await Assert.That(pair.Harness.Restarts.Origin).IsGreaterThanOrEqualTo(3).Because(string.Join("\n", restarts.Notes));
    await Assert.That(pair.Harness.Restarts.Consumer).IsGreaterThanOrEqualTo(2).Because(string.Join("\n", restarts.Notes));
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  [Test]
  public async Task ARestart_FindsTheObjectsItsSideArchivedBefore_AsStorageOutsideTheServiceAsync() {
    await using var pair = await IntegrityEraFixtureTests.EraShapeAsync(IntegrityEra.ObjectArchivesBeforePositionsKept, ConnectionString, DbContextOptions);
    await pair.RestartAsync("origin");

    _ = await ConvergenceRunner.CycleAsync(pair, 1);

    await Assert.That(await TwoServiceHarness.CountAsync(pair.Harness.Origin, "SELECT count(*) FROM wh_archived_event_positions"))
      .IsGreaterThan(0L).Because("the restarted origin indexes the positions of the objects its earlier process archived");
  }

  [Test]
  public async Task LostInFlight_LosesOneAnswerOfEachKindSent_AndThePairStillConvergesAsync() {
    await using var pair = await _baseWithAGapAsync();
    var lost = new Restarts(lose: true);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [lost]));

    await Assert.That(pair.Harness.Lost.Select(l => l.Kind)).Contains(nameof(Whizbang.Core.Messaging.IntegrityManifest))
      .Because(string.Join("\n", lost.Notes));
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  [Test]
  public async Task AnEarlierReleaseInstance_BesideACurrentOne_KeepsTheStreamOrderGateClosed_UntilItStopsAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var store = pair.Harness.Consumer;
    var earlier = TrackedGuid.New().Value;
    await Assert.That(await pair.Harness.RecordHeartbeatAsync(store, earlier, TwoServiceRelease.BeforeTheRound)).IsTrue();
    await Assert.That(await pair.Harness.RecordThisBuildsHeartbeatAsync(store)).IsTrue();

    var beside = await _gateAsync(store);
    await TwoServiceHarness.StopInstanceAsync(store, earlier);
    var after = await _gateAsync(store);

    await Assert.That(beside).StartsWith("closed (1 of 2").Because("an instance of the release before the round writes no stream order marker");
    await Assert.That(after).IsEqualTo("opened").Because("once it stops, every live instance orders by origin stream version");
  }

  [Test]
  public async Task RollingDeploy_HoldsRuleOneWhileAnEarlierInstanceIsLive_ThenLatchesRuleTwo_AndConvergesAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var deploy = new RollingDeploy();

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [deploy]));

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(["origin", "consumer"]);
  }

  [Test]
  public async Task EarlierReleaseOnEitherSide_AnswersAndReadsNoStreamVersions_AndThePairStillConvergesAsync() {
    foreach (var side in new[] { "origin", "consumer" }) {
      await using var pair = await IntegrityEraFixtureTests.EraShapeAsync(IntegrityEra.ReceivedWithoutOriginStreamVersion, ConnectionString, DbContextOptions);
      var earlier = new EarlierReleasePeer(side);

      var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [earlier]));

      await Assert.That(earlier.Accepts(result.Verdict)).IsTrue().Because($"{side}: {result.Verdict}\n{result.Report}");
      await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).DoesNotContain(side)
        .Because("a side whose only instance predates the round stays on rule 1");
    }
  }

  [Test]
  public async Task ClockSkew_RunsTheOriginAheadThenBehind_AndThePairStillConvergesAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var skew = new ClockSkew(TimeSpan.FromDays(2));
    var seen = new List<TimeSpan>();
    var probe = new SkewProbe(seen);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [skew, probe]));

    await Assert.That(seen.Take(6)).IsEquivalentTo([TimeSpan.FromDays(2), TimeSpan.FromDays(2), TimeSpan.FromDays(2),
      TimeSpan.FromDays(-2), TimeSpan.FromDays(-2), TimeSpan.FromDays(-2)]);
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  [Test]
  public async Task Tenants_WriteABrokenTenantAndTwoHealthyOnes_TheCensusNamesEachBlockersTenantAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var tenants = new Tenants();

    await tenants.PrepareAsync(pair);
    var census = await ConvergenceCensus.TakeAsync(pair);

    await Assert.That(census.Blockers.Where(b => b.StreamId == tenants.BrokenStream).Select(b => b.Kind)).IsEquivalentTo([BlockerKind.NeverReceived])
      .Because("the broken tenant's middle event never reached the consumer, and the origin purged its stream");
    await Assert.That(census.Blockers.Count(b => Tenants.Healthy.Contains(b.Tenant))).IsEqualTo(2)
      .Because("each healthy tenant misses one event before the run repairs it");
  }

  [Test]
  public async Task Tenants_OneBrokenTenant_DoesNotHoldTheHealthyTenantsBackAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var tenants = new Tenants();

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [tenants]));

    await Assert.That(tenants.Accepts(result.Verdict)).IsTrue().Because($"{result.Verdict}\n{result.Report}");
  }

  /// <summary>
  /// #3051: a seal stopped at an event nobody can redeliver must not hide the gaps above it, in another tenant (the healthy
  /// tenants one audit's reach above the broken one) or in its own (a repairable gap three audits' reach above a blocker low
  /// in the same tenant's history). The gaps are repaired within the audits it takes the seal to reach the blocker, plus a
  /// walk of the history above it at the budget left beside the window at the seal (a window per audit for the blocker,
  /// the rest for history the last audit did not reach), plus the repair and the audit that verifies it; the seal stays
  /// at the blocker and passes nothing.
  /// </summary>
  [Test]
  [Arguments(false, 1)]
  [Arguments(true, 3)]
  public async Task ABlockerNeverHoldsBackTheRepairOfAGapAboveIt_InAnotherTenantOrItsOwnAsync(bool oneTenant, int reaches) {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var tenants = new Tenants(oneTenant: oneTenant, reaches: reaches);
    var options = pair.Harness.Options;
    var width = (long)options.MaxAuditWindowSequences;
    var reach = width * options.MaxAuditWindowsPerAudit;

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [tenants]));

    await Assert.That(result.Verdict.Capability & CapabilityFinding.HealthyTenantBlocked).IsEqualTo(CapabilityFinding.None)
      .Because($"a gap above the stuck seal is compared and repaired on schedule\n{result.Report}");
    await Assert.That(result.Verdict.SealedOverDifference).IsFalse().Because(result.Report);
    await Assert.That(result.Verdict.FirstBlocker).IsEqualTo(BlockerKind.NeverReceived)
      .Because($"the seal stays at the event nobody can redeliver\n{result.Report}");
    var seal = result.Census.Seal;
    var catchUp = (int)Math.Ceiling(seal / (double)reach);
    var walk = (int)Math.Ceiling((result.Census.OriginHead - seal) / (double)(reach - width));
    await Assert.That(result.FixedPointCycle).IsBetween(1, catchUp + walk + 2)
      .Because($"bounded: {catchUp} audit(s) to the blocker, {walk} to walk past it, one to repair and one to verify\n{result.Report}");
  }

  /// <summary>
  /// The broken tenant alone: an event the origin wrote and kept the position of, which the consumer never received, and
  /// whose stream the origin then purged, so nobody can redeliver it. The pair must stop at it, never seal over it, record
  /// it where an operator sees it, and not ask for it again every cycle.
  /// </summary>
  [Test]
  public async Task AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var purged = new Tenants(healthy: false);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [purged]));

    await Assert.That(purged.Accepts(result.Verdict)).IsTrue().Because($"{result.Verdict}\n{result.Report}");
  }

  /// <summary>
  /// #2994 with migration 1207 (option A on the convergence round): once the stream order switch opens, an instance of the
  /// release before it starting up on the consumer's store is refused by the startup gate, which names the switch; started
  /// once with Whizbang:Startup:Platform:AllowLossyRollback=true it reverses 1207 to 1200 and the switch with it, and serves
  /// on rule 1. This build then deploys again: it applies 1200 to 1207 again, the gate latches rule 2 once more, and the pair
  /// converges again with nothing sealed over.
  /// </summary>
  [Test]
  public async Task AfterTheSwitch_AnEarlierInstanceIsRefusedAtStartup_AndAllowLossyRollbackReturnsThePairToRuleOneAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    await pair.UpgradeTheFleetAsync();
    var switched = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(["origin", "consumer"]);
    await Assert.That(switched.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(switched.Report);

    var consumer = pair.Harness.Consumer;
    StartupAssessment refused, allowed, served;
    int reversed;
    await using (var conn = await IntegrityServiceNode.OpenAsync(consumer)) {
      var older = await StreamOrderSwitchFixture.MakeTheReleaseBeforeTheSwitchAsync(conn);
      refused = await StreamOrderSwitchFixture.AssessAsync(conn, older, SchemaGateOverrides.None);
      allowed = await StreamOrderSwitchFixture.AssessAsync(conn, older, StreamOrderSwitchFixture.AllowLossyPlatformRollback);
      reversed = allowed.Rollback is null ? 0 : await StreamOrderSwitchFixture.RollBackAsync(consumer.ConnectionString, older, allowed);
      served = await StreamOrderSwitchFixture.AssessAsync(conn, older, SchemaGateOverrides.None);
    }

    await Assert.That(refused.Verdict).IsEqualTo(StartupVerdict.StandDown).Because(refused.Reason);
    await Assert.That(refused.Reason).Contains(StreamOrderSwitchFixture.SWITCH_ROW_PREFIX).Because("the refusal names the switch");
    await Assert.That(allowed.Verdict).IsEqualTo(StartupVerdict.Migrate).Because(allowed.Reason);
    await Assert.That(reversed).IsEqualTo(9).Because("1200 to 1207 and the switch");
    await Assert.That(served.Verdict).IsEqualTo(StartupVerdict.Current).Because("the release before the switch serves on rule 1: " + served.Reason);
    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(["origin"])
      .Because("the rollback cleared the consumer's switch");

    // This build deploys on the consumer again: its schema pass applies 1200 to 1207 again, and its instance restarts.
    await using (var context = new WorkCoordinationDbContext(consumer.Options)) {
      await context.EnsureWhizbangDatabaseInitializedAsync();
    }
    await pair.Harness.RestartConsumerAsync();
    await pair.UpgradeTheFleetAsync();
    var again = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(["origin", "consumer"]);
    await Assert.That(again.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(again.Report);
  }


  /// <summary>
  /// The era runs' base pair with no era written over it: the consumer misses one event the origin can redeliver, so a run
  /// audits, drills down, repairs and seals, and every kind of request and answer crosses the wire. It converges.
  /// </summary>
  private async Task<ConvergencePair> _baseWithAGapAsync() {
    var pair = await IntegrityEraFixtureTests.EraPairAsync(IntegrityEra.ReceivedWithoutOriginStreamVersion, ConnectionString, DbContextOptions);
    _ = await IntegrityEraFixtureTests.BaseAsync(pair);
    return pair;
  }

  private static async Task<string> _gateAsync(TwoServiceStore store) {
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_open_stream_order_gate()";
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Records the origin clock's skew at the start of each cycle, after the skew capability set it.</summary>
  private sealed class SkewProbe(List<TimeSpan> seen) : ConvergenceCapability {
    public override string Name => "skew-probe";

    public override Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
      if (step == ConvergenceCycle.Steps[0]) {
        seen.Add(pair.OriginClock.GetUtcNow() - pair.Clock.GetUtcNow());
      }
      return Task.FromResult(true);
    }
  }
}
