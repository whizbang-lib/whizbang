// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #2991 (b): who reads the placed children's record. The windowed folds read it through one helper,
/// <c>_wh_placed_child_corrections</c>, or, for a type-level fold that also counts what a cut carried, its epoch variant
/// <c>_wh_placed_child_epoch_corrections</c> (#3035); the stored digest's readers through
/// <c>wh_placed_child_stored_corrections</c> (#3035); the exclusion adjustment by its mark's primary key (#3035); the
/// operator's identification of legacy composite children counts it by its origin index (#3184), and its health step lists the origins by that index (#3388); and the fill writes it. Nothing else names the table. The write paths that run on
/// every emit, claim and inbox store (the stored-digest fold, the held-totals triggers, the claim, the inbox store, the emit
/// chains and the sealed-epoch touch) never read it at all: the only read reachable from them is the epoch fold a commit
/// refolds when a write lands in a sealed epoch. Each check reads each function's latest definition across the migrations,
/// comments removed.
/// </summary>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1192_APlacedChildFoldsUnderTheOriginsId.sql</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class PlacedChildOriginIdReadGuardTests {
  private const string TABLE = "wh_placed_child_origin_ids";
  private const string HELPER = "_wh_placed_child_corrections";
  private const string EPOCH_HELPER = "_wh_placed_child_epoch_corrections";
  private const string STORED_HELPER = "wh_placed_child_stored_corrections";

  /// <summary>The write paths every emit, claim and inbox store runs.</summary>
  private static readonly string[] _hotPaths = [
    "_wh_fold_stream_digests", "_wh_track_unsequenced_digest", "_wh_clear_unsequenced_digests", "claim_work",
    "store_inbox_messages", "_emit_event_store_chain", "_emit_event_store_chain_for_inbox", "_wh_store_held_inbox_events",
    "_wh_touch_sealed_epochs", "_wh_touch_sealed_epochs_on_insert", "_wh_touch_sealed_epochs_on_update",
  ];

  /// <summary>
  /// The folds that hash an event id over a window of origin positions, found by machine (each latest definition hashing an
  /// event id with <c>_wh_digest_lane</c>, less the stored-digest writers and the unsequenced, carried and verified-placement
  /// folds, none of which holds a placed child at its position) and named here so a fold that stops reading the helper fails.
  /// The epoch fold's body is <c>_wh_read_epoch_buckets</c> since 1329 (#3087); <c>_wh_epoch_buckets</c> returns what it reads.
  /// </summary>
  private static readonly string[] _windowedFolds = [
    "_wh_read_epoch_buckets", "compute_type_digests_epoch", "compute_type_digests_epoch_window",
    "wh_compute_stream_digests_window", "wh_compute_stream_digests_window_streams",
  ];

  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex LineComment();

  [Test]
  public async Task NoHotWritePath_ReadsThePlacedChildRecordAsync() {
    var latest = _latest(_migrations());
    await Assert.That(_hotPaths.Where(f => !latest.ContainsKey(f))).IsEmpty()
      .Because("precondition: every hot path named is still defined, or the guard would pass by reading nothing");

    List<string> offenders = [.. _hotPaths.Where(f => _reads(latest[f]))];

    await Assert.That(offenders).IsEmpty()
      .Because("these run on every emit, claim or inbox store and must not read the placed children's record: "
        + string.Join(", ", offenders));
  }

  [Test]
  public async Task TheRecord_IsReadOnlyThroughTheOneHelper_AndEveryWindowedFoldReadsItAsync() {
    var latest = _latest(_migrations());

    List<string> namesTheTable = [.. latest.Where(f => f.Value.Contains(TABLE, StringComparison.Ordinal)).Select(f => f.Key).Order(StringComparer.Ordinal)];
    List<string> missing = [.. _windowedFolds.Where(f => !latest[f].Contains(HELPER + "(", StringComparison.Ordinal)
                                                       && !latest[f].Contains(EPOCH_HELPER + "(", StringComparison.Ordinal))];

    await Assert.That(namesTheTable).IsEquivalentTo(
        [HELPER, EPOCH_HELPER, STORED_HELPER, "wh_integrity_exclusion_adjustment", "wh_legacy_composite_child_origins",
          "wh_legacy_composite_children", "wh_placed_child_reask_ask", "wh_record_placed_child_origin_ids"])
      .Because("the helpers are the record's readers, the exclusion adjustment reads one mark's child by its key, the "
        + "re-ask reads only whether a child's id is recorded (#3010), the operator's identification counts the placed "
        + "children by the record's origin index and folds nothing (#3184), its health step lists the record's origins by the "
        + "same index (#3388), and the fill's record function is its one writer");
    await Assert.That(missing).IsEmpty()
      .Because("each windowed fold hashing an event id reads the correction, or it folds a placed child under its legacy id: "
        + string.Join(", ", missing));
  }

  [Test]
  public async Task TheGuard_FlagsAReadOfTheTableOrTheHelper_AndNotACommentAsync() {
    var probe = _latest([
      ("001_a.sql", $"""
        CREATE OR REPLACE FUNCTION __SCHEMA__.reads_the_table() RETURNS void AS $$ SELECT 1 FROM __SCHEMA__.{TABLE} $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.reads_the_helper() RETURNS void AS $$ SELECT 1 FROM __SCHEMA__.{HELPER}(NULL, 0, 1, NULL, NULL, NULL) $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.names_it_in_a_comment() RETURNS void AS $$
          -- {TABLE}
          SELECT 1
        $$ LANGUAGE sql;
        """),
    ]);

    await Assert.That(probe.Where(f => _reads(f.Value)).Select(f => f.Key).Order(StringComparer.Ordinal))
      .IsEquivalentTo(["reads_the_helper", "reads_the_table"]);
  }

  // Every helper's name holds "wh_placed_child_", as the table's does.
  private static bool _reads(string body) => body.Contains("wh_placed_child_", StringComparison.Ordinal);

  private static Dictionary<string, string> _latest(IEnumerable<(string Name, string Sql)> migrations) =>
    MigrationFunctionBodies.LastWord(migrations.Select(m => (m.Name, LineComment().Replace(m.Sql, ""))))
      .ToDictionary(f => f.Key, f => f.Value.NormalizedBody, StringComparer.Ordinal);

  private static IEnumerable<(string Name, string Sql)> _migrations() {
    var directory = Path.Combine(_repositoryRoot(), "src", "Whizbang.Data.Postgres", "Migrations");
    return Directory.EnumerateFiles(directory, "*.sql")
      .Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
      .Order(MigrationFileOrder.Instance)
      .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));
  }

  private static string _repositoryRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !(Directory.Exists(Path.Combine(dir.FullName, "src")) && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return dir?.FullName ?? throw new InvalidOperationException("could not find the repository root");
  }
}
