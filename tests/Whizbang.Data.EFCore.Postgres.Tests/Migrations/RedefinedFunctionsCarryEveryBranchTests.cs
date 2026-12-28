// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// A function redefined by more than one migration ends with a definition that carries every redefinition's change. Each
/// migration replaces a function whole, and migrations apply in number order, so when two branches each copy a function
/// from the same earlier definition and change it, the higher-numbered copy wins and the other branch's change is gone
/// with no error anywhere (two bundles hit this: the claim functions in #2555/#2558, and the integrity and sequencing
/// bundle, where the derived-id refusal's copies of the event store chain would have dropped the stream version queued
/// perspective work carries).
/// </summary>
/// <remarks>
/// <para>
/// Reading the files cannot say which definition "wins" by intent, but it can say which definition each one was copied
/// from: the earlier one it is most similar to. A change on the final definition's own line of descent was seen by every
/// later author, who may undo it on purpose. A change on any other line was never seen, and must be in the final
/// definition (see <see cref="FunctionRedefinitionLineage"/> for how a change is matched).
/// </para>
/// <para>
/// The rule applies from <see cref="FIRST_GUARDED_MIGRATION"/>: the definitions before it are history, some of it changed
/// on purpose by a migration copied from an older definition. From it on, a redefinition copies the function's current
/// last word, which is also the only way a deliberate removal passes.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/migrations#a-redefinition-copies-the-last-word</docs>
[Category("Migrations")]
[Category("Shard3")]
public class RedefinedFunctionsCarryEveryBranchTests {
  /// <summary>The first migration the rule applies to: the first after the history it found already in place.</summary>
  public const int FIRST_GUARDED_MIGRATION = 905;

  private const string BASE = """
    CREATE OR REPLACE FUNCTION __SCHEMA__.fn(p_id UUID) RETURNS VOID AS $$
    BEGIN
      INSERT INTO t (id, a) VALUES (p_id, 1);
      UPDATE t SET b = 2 WHERE id = p_id;
    END;
    $$ LANGUAGE plpgsql;
    """;

  // Branch one adds a statement; branch two adds a column. Both copy BASE.
  private const string BRANCH_ONE = """
    CREATE OR REPLACE FUNCTION __SCHEMA__.fn(p_id UUID) RETURNS VOID AS $$
    BEGIN
      INSERT INTO t (id, a) VALUES (p_id, 1);
      UPDATE t SET b = 2 WHERE id = p_id;
      PERFORM __SCHEMA__.branch_one_audit(p_id);
    END;
    $$ LANGUAGE plpgsql;
    """;

  private const string BRANCH_TWO = """
    CREATE OR REPLACE FUNCTION __SCHEMA__.fn(p_id UUID) RETURNS VOID AS $$
    BEGIN
      INSERT INTO t (id, a, branch_two_version) VALUES (p_id, 1, 7);
      UPDATE t SET b = 2 WHERE id = p_id;
    END;
    $$ LANGUAGE plpgsql;
    """;

  private const string BOTH = """
    CREATE OR REPLACE FUNCTION __SCHEMA__.fn(p_id UUID) RETURNS VOID AS $$
    BEGIN
      -- merged: both branches' changes
      INSERT INTO t (id, a, branch_two_version) VALUES (p_id, 1, 7);
      UPDATE t SET b = 2 WHERE id = p_id;
      PERFORM __SCHEMA__.branch_one_audit(p_id);
    END;
    $$ LANGUAGE plpgsql;
    """;

  /// <summary>
  /// Functions whose body a migration moved to another function, leaving a wrapper that calls it: each is checked against
  /// the definitions of the function its body now lives in.
  /// </summary>
  private static readonly Dictionary<string, string> _movedBodies = new(StringComparer.Ordinal) {
    // 1142 (#2958): the inbox chain's body, which the drain's store pass also calls, filtered to its streams.
    ["_emit_event_store_chain_for_inbox"] = "_wh_emit_received_events",
    // 1250 (#3024): the rewrite notes are ranges; 408's and 1172's notes call the range note, whose arity is new.
    ["_wh_note_origin_rewrite"] = "_wh_note_origin_rewrite_range",
    ["_wh_note_origin_rewrite_types"] = "_wh_note_origin_rewrite_range",
    // 1250 (#3046): the range refold with the types the caller changed, under a name of its own (no overload).
    ["_wh_refold_epochs_covering"] = "_wh_refold_epochs_covering_types",
    // 1329 (#3087): the epoch fold reads its range once and can say the range is unsettled, under a name of its own
    // (214's and 216's COMMENT ON name _wh_epoch_buckets without its arguments, so it cannot take an overload).
    ["_wh_epoch_buckets"] = "_wh_read_epoch_buckets",
    // 1337 (#3087): the closure skips the lanes its cycle found blocked and answers the ones it finds, under a name of its
    // own (092's COMMENT ON names close_digest_epochs without its arguments, so it cannot take an overload).
    ["close_digest_epochs"] = "wh_close_digest_epochs",
    // 1790 (#3359): the pick by recorded type, under a name of its own; the function checks that type before it returns one.
    ["wh_stream_policy_candidates"] = "_wh_pick_policy_streams",
    // 1251 (#3024): the floor guard is the ranges guard with one range from the floor.
    ["wh_integrity_seal_guard"] = "wh_integrity_seal_guard_ranges",
    // 1203 (#2994): the re-sequence apply, which takes the rule its caller planned by; the wrapper is the call of an
    // earlier release, which plans by rule 1.
    ["wh_resequence_stream"] = "wh_resequence_stream_by_rule",
    // 1671 (#3321): the held-subset search with the excluded events it settles as a seventh column, under a name of its own
    // (1574 redefines the six-column function without dropping it, so its result cannot change); the wrapper is the call of an
    // earlier release. Named before the entry below, whose body moved to this one first.
    ["wh_verified_placement_place_subset_within"] = "wh_verified_placement_search_subset",
    // 1560 (#3243): the held-subset placement with the pair bound of its search by digest, under a name of its own (1442
    // redefines the thirteen-argument function without clearing overloads, so it cannot take a fourteenth argument); the
    // wrapper is the call of an earlier release, at the default bound.
    ["wh_verified_placement_place_subset"] = "wh_verified_placement_place_subset_within",
  };

  /// <summary>
  /// Rewrites that take earlier changes out on purpose, where the lineage cannot see the descent: the similarity it reads
  /// a parent by favors the shortest ancestor once a rewrite removes what later migrations added. Each names the function,
  /// the rewriting migration, the migrations whose changes it removes, and why; only those changes, dropped by that
  /// migration, are allowed, and an allowance that matches nothing fails, so the list cannot go stale.
  /// </summary>
  private static readonly (string Function, string FinalMigration, string[] From, string Reason)[] _rewrittenOnPurpose = [
    ("wh_rewind_fan_out_rows_applied_late", "1393_AFanOutAppliedLateFollowsTheOneOrder",
      ["915_AFanOutsProducerOrderReadsItsOriginStreamVersion", "1205_AFanOutsProducerOrderFollowsTheStreamOrderRuleInForce"],
      "#3132: copied from 1205, its pairwise comparison of two fan-outs (915's versions, 1205's rule 2 branch) replaced by "
      + "the one order, wh_received_stream_order, which carries both rules"),
    ("wh_partition_partman", "1533_PgPartmanSplitsOneIntervalPerPass", ["1470_PgPartmanSplitsDefaultPartitionBeforeCreateParent"],
      "#3220: copied from 1470, its loop over every conflicting interval in epoch-second steps replaced by one interval's "
      + "split per pass in interval arithmetic"),
    ("wh_record_origin_answers_ids", "1600_ATwinsCompositeIsAskedAgainInBoundedBatches", ["1571_AnOldOriginsUnknownBesideATwinDoesNotCount"],
      "#3281: copied from 1571, its re-ask of every twinned composite's children inside the answer's transaction replaced by "
      + "a cursor the same write records as due; wh_origin_position_twin_reask asks them again in bounded batches, by the same "
      + "twin rule, and wakes the walk"),
    ("wh_acknowledge_handover", "1713_BulkWritersLockTheirRowsInOrder", ["1141_AnInboxRowNamesItsIntakeOwner"],
      "#3004: copied from 1141, both of its steps kept. The unbounded intake-owner rewrite is the same function's bounded one, "
      + "which says whether it finished, and the flip's record also stores that, so wh_finish_intake_rewrites does the rest"),
    ("wh_complete_expired_handovers", "1713_BulkWritersLockTheirRowsInOrder", ["1141_AnInboxRowNamesItsIntakeOwner"],
      "#3004: as wh_acknowledge_handover: 1141's rewrite and flip record, bounded, with what is left recorded"),
  ];

  private static IReadOnlyList<LostRedefinitionChange> _lost(params (string Name, string Sql)[] migrations) =>
    FunctionRedefinitionLineage.LostChanges(migrations, 900);

  [Test]
  public async Task TwoBranchesCopyingTheSameDefinition_TheLaterDropsTheEarliersChange_IsReportedAsync() {
    var lost = _lost(("100_Base", BASE), ("901_BranchOne", BRANCH_ONE), ("902_BranchTwo", BRANCH_TWO));

    await Assert.That(lost.Count).IsEqualTo(1);
    await Assert.That(lost[0].Function).IsEqualTo("fn");
    await Assert.That(lost[0].Migration).IsEqualTo("901_BranchOne");
    await Assert.That(lost[0].FinalMigration).IsEqualTo("902_BranchTwo");
    await Assert.That(lost[0].Fragment).Contains("branch_one_audit");
    await Assert.That(lost[0].ToString()).Contains("does not descend from it");
  }

  [Test]
  public async Task AChangeToALineTheOtherBranchAlsoRewrote_IsReportedByTheTokensItGainedAsync() {
    // Branch two's rewrite of the insert loses to a copy of BASE that only adds branch one's statement.
    var lost = _lost(("100_Base", BASE), ("901_BranchTwo", BRANCH_TWO), ("902_BranchOne", BRANCH_ONE));

    // The rewrite gained two runs of tokens: the column and its value. Each is a lost change.
    await Assert.That(lost.Select(l => l.Fragment)).IsEquivalentTo(["branch_two_version", "7"]);
    await Assert.That(lost.Select(l => l.Migration).Distinct()).IsEquivalentTo(["901_BranchTwo"]);
  }

  [Test]
  public async Task AMergedRedefinitionCarryingBothChanges_LosesNothingAsync() {
    var lost = _lost(("100_Base", BASE), ("901_BranchOne", BRANCH_ONE), ("902_BranchTwo", BRANCH_TWO), ("903_Both", BOTH));

    await Assert.That(lost).IsEmpty();
  }

  [Test]
  public async Task AChangeUndoneByADescendant_IsDeliberate_AndNotReportedAsync() {
    // 902 copies 901 (its author saw the statement) and takes it out again.
    var lost = _lost(("100_Base", BASE), ("901_BranchOne", BRANCH_ONE), ("902_Undo", BASE));

    await Assert.That(lost).IsEmpty();
  }

  [Test]
  public async Task ARemovalTheFinalDefinitionStillHas_IsReportedAsync() {
    const string removesUpdate = """
      CREATE OR REPLACE FUNCTION __SCHEMA__.fn(p_id UUID) RETURNS VOID AS $$
      BEGIN
        INSERT INTO t (id, a) VALUES (p_id, 1);
      END;
      $$ LANGUAGE plpgsql;
      """;
    var lost = _lost(("100_Base", BASE), ("901_RemovesUpdate", removesUpdate), ("902_BranchOne", BRANCH_ONE));

    await Assert.That(lost.Count).IsEqualTo(1);
    await Assert.That(lost[0].Fragment).StartsWith("removed:");
  }

  [Test]
  public async Task AFunctionNewInTheGuardedRange_ComparesItsRedefinitionsWithEachOtherAsync() {
    // No definition below the floor: 902 and 903 both copy 901, and 903 drops 902's statement.
    var lost = _lost(("901_New", BASE), ("902_BranchOne", BRANCH_ONE), ("903_BranchTwo", BRANCH_TWO));

    await Assert.That(lost.Count).IsEqualTo(1);
    await Assert.That(lost[0].Migration).IsEqualTo("902_BranchOne");
  }

  [Test]
  public async Task OneRedefinitionInTheGuardedRange_HasNothingToLoseAsync() {
    var lost = _lost(("100_Base", BASE), ("800_BranchOne", BRANCH_ONE), ("901_BranchTwo", BRANCH_TWO));

    await Assert.That(lost).IsEmpty().Because("800 is history below the floor; only 901 redefines in the guarded range");
  }

  [Test]
  public async Task CommentsWhitespaceAndDynamicTemplates_AreNotChangesAsync() {
    const string dynamicTemplate = """
      DO $do$ BEGIN EXECUTE format('CREATE OR REPLACE FUNCTION %I.fn(p_id UUID) RETURNS VOID AS $f$ BEGIN END; $f$ LANGUAGE plpgsql', 'x'); END $do$;
      """;
    var definitions = FunctionRedefinitionLineage.DefinitionsByFunction([("901_Dynamic", dynamicTemplate)]);
    await Assert.That(definitions.ContainsKey("fn")).IsFalse();

    // The merge carries branch one's statement rewrapped over two lines and under a comment: still carried.
    var rewrapped = BOTH.Replace("PERFORM __SCHEMA__.branch_one_audit(p_id);",
      "-- a note about it\n  PERFORM __SCHEMA__.branch_one_audit(\n      p_id);", StringComparison.Ordinal);
    var lost = _lost(("100_Base", BASE), ("901_BranchOne", BRANCH_ONE), ("902_BranchTwo", BRANCH_TWO), ("903_Both", rewrapped));
    await Assert.That(lost).IsEmpty();
  }

  [Test]
  public async Task WithinOneFile_TheLastDefinitionCountsAsync() {
    var definitions = FunctionRedefinitionLineage.DefinitionsByFunction([("901_Twice", BASE + "\n" + BRANCH_ONE)]);

    await Assert.That(definitions["fn"].Count).IsEqualTo(1);
    await Assert.That(string.Join(' ', definitions["fn"][0].Lines)).Contains("branch_one_audit");
  }

  /// <summary>903 moves fn's body to fn_body, leaving fn a wrapper that calls it.</summary>
  private static string _moved(string body) => """
    CREATE OR REPLACE FUNCTION __SCHEMA__.fn(p_id UUID) RETURNS VOID AS $$
    BEGIN
      PERFORM __SCHEMA__.fn_body(p_id);
    END;
    $$ LANGUAGE plpgsql;
    """ + "\n" + body.Replace("__SCHEMA__.fn(", "__SCHEMA__.fn_body(", StringComparison.Ordinal);

  private static readonly Dictionary<string, string> _fnMovedToBody = new(StringComparer.Ordinal) { ["fn"] = "fn_body" };

  [Test]
  public async Task ABodyMovedToAnotherFunction_IsCheckedWhereItNowLives_SoTheWrapperLosesNothingAsync() {
    (string, string)[] migrations = [("100_Base", BASE), ("901_BranchOne", BRANCH_ONE), ("902_BranchTwo", BRANCH_TWO),
      ("903_Both", BOTH), ("904_Moved", _moved(BOTH))];

    var unmapped = FunctionRedefinitionLineage.LostChanges(migrations, 900);
    var mapped = FunctionRedefinitionLineage.LostChanges(migrations, 900, _fnMovedToBody);

    await Assert.That(unmapped).IsNotEmpty().Because("precondition: read by name alone, the wrapper carries neither branch");
    await Assert.That(mapped).IsEmpty().Because("both branches' changes live on in fn_body, where fn's body moved");
  }

  [Test]
  public async Task ABodyMovedToAnotherFunction_ThatDropsABranchesChange_IsReportedAgainstItsNewHomeAsync() {
    // The move copies branch two's definition and so drops branch one's statement.
    (string, string)[] migrations = [("100_Base", BASE), ("901_BranchOne", BRANCH_ONE), ("902_BranchTwo", BRANCH_TWO),
      ("903_Moved", _moved(BRANCH_TWO))];

    var lost = FunctionRedefinitionLineage.LostChanges(migrations, 900, _fnMovedToBody);

    await Assert.That(lost.Count).IsEqualTo(1);
    await Assert.That(lost[0].Function).IsEqualTo("fn");
    await Assert.That(lost[0].Migration).IsEqualTo("901_BranchOne");
    await Assert.That(lost[0].FinalMigration).IsEqualTo("903_Moved");
    await Assert.That(lost[0].Fragment).Contains("branch_one_audit");
  }

  // ── the rule, over the migrations this library ships ──────────────────────

  [Test]
  public async Task EveryFunctionRedefinedMoreThanOnce_FinalDefinitionCarriesEveryRedefinitionsChangeAsync() {
    var migrations = new PostgresMigrationProvider().GetMigrations().Select(m => (m.Name, m.Sql)).ToList();

    var definitions = FunctionRedefinitionLineage.DefinitionsByFunction(migrations);
    foreach (var (function, movedTo) in _movedBodies) {
      await Assert.That(string.Join(' ', definitions[function][^1].Lines)).Contains(movedTo)
        .Because($"{function}'s body moved to {movedTo}, so its final definition calls it");
    }

    var found = FunctionRedefinitionLineage.LostChanges(migrations, FIRST_GUARDED_MIGRATION, _movedBodies);
    bool onPurpose(LostRedefinitionChange change, (string Function, string FinalMigration, string[] From, string Reason) rewrite) =>
      change.Function == rewrite.Function && change.FinalMigration == rewrite.FinalMigration && rewrite.From.Contains(change.Migration);
    var lost = found.Where(c => !_rewrittenOnPurpose.Any(r => onPurpose(c, r))).ToList();
    var stale = _rewrittenOnPurpose.Where(r => !found.Any(c => onPurpose(c, r))).Select(r => $"{r.Function} in {r.FinalMigration}").ToList();

    await Assert.That(stale).IsEmpty()
      .Because("these allowances match no dropped change any more; remove them: " + string.Join(", ", stale));
    await Assert.That(lost).IsEmpty()
      .Because("a redefinition copies the function's last word, carrying every earlier migration's change; these were dropped:\n"
               + string.Join('\n', lost));
  }
}
