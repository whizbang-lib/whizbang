// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3184 in the whole engine: a consumer holds a legacy composite child beside the origin's copy of it
/// (<c>legacy-children-beside-a-duplicate-not-yet-excluded</c>, era LegacyCompositeChildIds). Left alone, the #2818 rule
/// excludes the duplicate only once the origin has answered it unknown three times, asked once a day. The operator's
/// cleanup, applied before the run, excludes it in the first cycle through the exclusion step, so the rule's re-asks never
/// happen and the duplicate stops holding its window days sooner.
/// </summary>
/// <docs>resilience/legacy-composite-children#clearing-the-duplicates</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresLegacyCompositeChildren.cs</code-under-test>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class LegacyDuplicateCleanupConvergenceTests : EFCoreTestBase {
  private const string SCENARIO = "legacy-children-beside-a-duplicate-not-yet-excluded";

  [Test]
  public async Task WithTheCleanupApplied_TheDuplicateIsExcludedOnTheFirstDay_WithoutTheRulesReAsks_AndThePairConvergesAsync() {
    await using var pair = await ConvergenceScenarios.All.Single(s => s.Name == SCENARIO).BuildAsync(ConnectionString, DbContextOptions);
    var children = _children(pair);
    var duplicate = (await children.IdentifyAsync()).Counts.Single(c => c.State == LegacyCompositeChildState.EligibleDuplicate)
      .SampleEventIds.Single();

    var cleanup = await children.ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest { RequestedBy = "operator-a", Apply = true });
    var result = await ConvergenceRunner.RunAsync(pair);
    Console.WriteLine($"{SCENARIO} with the cleanup: fixed point at cycle {result.FixedPointCycle}\n{string.Join("\n", result.CycleLog)}");

    await Assert.That(cleanup.RequestId.HasValue).IsTrue();
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(pair.Harness.PositionAsks().Count(a => a.EventIds.Contains(duplicate))).IsLessThanOrEqualTo(1)
      .Because("excluded by the first cycle's exclusion step, the duplicate is asked of the origin at most once, as every "
               + "pending exclusion mark is, to learn where the origin holds it; never the rule's three re-asks");
    var (by, at) = await _markedAsync(pair, duplicate);
    await Assert.That(by).IsEqualTo("operator-a");
    await Assert.That(at).IsLessThan(ConvergencePair.Start.AddDays(2))
      .Because("the cleanup excludes it in the first cycle, on the first day, through the operator's request");
  }

  [Test]
  public async Task WithoutIt_TheRuleExcludesTheDuplicate_OnlyOnceTheOriginHasAnsweredItUnknownThreeTimesAsync() {
    await using var pair = await ConvergenceScenarios.All.Single(s => s.Name == SCENARIO).BuildAsync(ConnectionString, DbContextOptions);
    var duplicate = (await _children(pair).IdentifyAsync()).Counts.Single(c => c.State == LegacyCompositeChildState.EligibleDuplicate)
      .SampleEventIds.Single();

    var result = await ConvergenceRunner.RunAsync(pair);
    Console.WriteLine($"{SCENARIO} without the cleanup: fixed point at cycle {result.FixedPointCycle}\n{string.Join("\n", result.CycleLog)}");

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(pair.Harness.PositionAsks().Count(a => a.EventIds.Contains(duplicate)))
      .IsEqualTo(pair.Harness.Options.OriginPositionFill.UnknownAnswersBeforeResolution)
      .Because("the rule asks the origin about the duplicate up to its bound before it excludes it");
    var (by, at) = await _markedAsync(pair, duplicate);
    await Assert.That(by).IsEqualTo("integrity (by rule)");
    await Assert.That(at).IsGreaterThanOrEqualTo(ConvergencePair.Start.AddDays(3))
      .Because($"the rule excludes it only after its re-asks, days after the cleanup would have (fixed point at cycle {result.FixedPointCycle})");
  }

  private static PostgresLegacyCompositeChildren _children(ConvergencePair pair) {
    var connection = new PostgresArchiveConnection(async ct => {
      var conn = new NpgsqlConnection(pair.Harness.Consumer.ConnectionString);
      await conn.OpenAsync(ct);
      return conn;
    }, "public");
    var options = new StreamIntegrityOptions();
    var exclusions = new PostgresIntegrityExclusions(connection, options, pair.Clock, TwoServiceHarness.CONSUMER_NAME,
      NullLogger.Instance);
    return new PostgresLegacyCompositeChildren(connection, exclusions, options, NullLogger.Instance);
  }

  private static async Task<(string By, DateTimeOffset At)> _markedAsync(ConvergencePair pair, Guid eventId) {
    await using var conn = new NpgsqlConnection(pair.Harness.Consumer.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT marked_by, marked_at FROM wh_integrity_exclusions WHERE event_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = eventId });
    await using var reader = await cmd.ExecuteReaderAsync();
    return await reader.ReadAsync() ? (reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1)) : ("not excluded", default);
  }
}
