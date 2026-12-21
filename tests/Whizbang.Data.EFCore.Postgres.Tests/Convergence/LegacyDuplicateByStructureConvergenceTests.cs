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
/// #3242 in the whole engine: a consumer holds a legacy composite child beside the origin's copy of it, and its copy's body
/// differs from the origin's in the fields the origin stamped at store time (era LegacyCompositeChildIds, bodies the
/// receiver rendered). The two are the same child by structure: same stream, same composite prefix, same ordinal, same type.
/// Recognized by structure, the duplicate is excluded, the origin places its siblings by correspondence, and the seal
/// reaches the origin's head; before, it was escalated to an operator and its siblings were never placed.
/// </summary>
/// <docs>resilience/legacy-composite-children#a-duplicate-is-recognized-by-structure</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/LegacyCompositeChildIds.cs</code-under-test>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class LegacyDuplicateByStructureConvergenceTests : EFCoreTestBase {
  private const string BESIDE_SIBLINGS = "legacy-child-duplicate-with-a-different-body-beside-unplaced-siblings";
  private const string ALONE = "legacy-child-duplicate-with-a-different-body-alone";

  [Test]
  public async Task ADuplicateWithADifferentBody_IsExcluded_ItsSiblingsArePlaced_AndThePairConvergesAsync() {
    await using var pair = await ConvergenceScenarios.All.Single(s => s.Name == BESIDE_SIBLINGS).BuildAsync(ConnectionString, DbContextOptions);
    var duplicate = await _heldLegacyAsync(pair, ConvergenceEmit.TypeOf<StepStamped>());
    Guid[] siblings = [await _heldLegacyAsync(pair, ConvergenceEmit.TypeOf<StepRecorded>()),
      await _heldLegacyAsync(pair, ConvergenceEmit.TypeOf<ItemCompleted>())];

    var result = await ConvergenceRunner.RunAsync(pair);
    Console.WriteLine($"{BESIDE_SIBLINGS}: fixed point at cycle {result.FixedPointCycle}\n{string.Join("\n", result.CycleLog)}");

    var (by, _) = await _markedAsync(pair, duplicate);
    await Assert.That(by).IsEqualTo("integrity (by rule)")
      .Because("the same child by structure as the origin's copy beside it is a duplicate, whatever its body");
    await Assert.That(await _placedAsync(pair, siblings)).IsEqualTo(siblings.Length)
      .Because("with the duplicate set aside, the composite's other children correspond exactly and are placed");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  [Test]
  public async Task ADuplicateWithADifferentBody_Alone_IsReportedEligible_ThenExcludedByRule_AndThePairConvergesAsync() {
    await using var pair = await ConvergenceScenarios.All.Single(s => s.Name == ALONE).BuildAsync(ConnectionString, DbContextOptions);
    var duplicate = await _heldLegacyAsync(pair, ConvergenceEmit.TypeOf<StepStamped>());
    var before = await _children(pair).IdentifyAsync();

    var result = await ConvergenceRunner.RunAsync(pair);
    Console.WriteLine($"{ALONE}: fixed point at cycle {result.FixedPointCycle}\n{string.Join("\n", result.CycleLog)}");

    await Assert.That(before.Counts.Where(c => c.State == LegacyCompositeChildState.EligibleDuplicate).SelectMany(c => c.SampleEventIds))
      .IsEquivalentTo([duplicate])
      .Because("no other child of its composite is held unplaced, so it is an eligible duplicate before any ask");
    var (by, _) = await _markedAsync(pair, duplicate);
    await Assert.That(by).IsEqualTo("integrity (by rule)");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  // The legacy child of a type the consumer holds without a position at the start: one per type in these scenarios.
  private static async Task<Guid> _heldLegacyAsync(ConvergencePair pair, string type) {
    await using var conn = new NpgsqlConnection(pair.Harness.Consumer.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_store WHERE event_type = $1 AND origin_commit_sequence IS NULL";
    cmd.Parameters.Add(new NpgsqlParameter { Value = type });
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static Task<long> _placedAsync(ConvergencePair pair, Guid[] events) =>
    TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = ANY(@ids)", ("ids", events));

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
