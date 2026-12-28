// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// Migrations whose correctness depends on being one transaction must not carry a commit boundary.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SchemaCommandBoundary"/> applies a marker-free script as one command on one
/// connection, which PostgreSQL runs as a single implicit transaction. A marker splits the script
/// into separately committed pieces, which is exactly right for a data rewrite an index depends on,
/// and exactly wrong for a migration that moves data between tables and then drops the columns it
/// came from.
/// </para>
/// <para>
/// The hazard is not theoretical and it is not loud. Split at the wrong place, a migration can
/// commit a column drop while the functions that read those columns have not been replaced yet, or
/// commit a backfill that a later piece then fails to build on, leaving a half-migrated schema that
/// the next attempt starts from rather than retries cleanly. Neither shows up as a test failure
/// anywhere else, because every individual statement is valid.
/// </para>
/// <para>
/// The rule checked here is general, and general is what makes it useful: a script that takes an
/// explicit table lock or drops a column is relying on everything around it committing together,
/// whatever else it does. It catches the hazard by shape rather than by name, so a migration written
/// next year is covered without anyone remembering to add it.
/// </para>
/// <para>
/// A per-migration named guard is deliberately NOT added here. A list of names that a migration can
/// simply be absent from is a gate that passes when the thing it guards has gone, which is the
/// failure mode this suite keeps finding in other people's tests and should not introduce into its
/// own. The shape rule covers the same hazard without that hole.
/// </para>
/// </remarks>
[Category("Shard3")]
public partial class MigrationTransactionBoundaryGuardTests {
  /// <summary>
  /// The columns migration 162 drops from <c>wh_inbox</c>, moved to <c>wh_inbox_state</c>.
  /// </summary>
  private static readonly string[] MOVED_COLUMNS = [
    "instance_id", "lease_expiry", "attempts", "processed_at", "scheduled_for",
    "failure_reason", "error", "chain_emitted_at", "status", "partition_number",
  ];

  /// <summary>
  /// The functions the enumeration identified as touching <c>wh_inbox</c>'s moved columns, and so
  /// needing redirection to <c>wh_inbox_state</c>.
  /// </summary>
  private static readonly string[] ENUMERATED = [
    "_emit_event_store_chain_for_inbox", "claim_orphaned_inbox", "claim_work",
    "cleanup_completed_streams", "cleanup_stale_instances", "commit_handler_batch_bulk",
    "count_outstanding_work", "deregister_instance", "fetch_inbox_batch",
    "find_stuck_inbox_rows", "move_to_dead_letters", "notify_scheduled_retry_due",
    "perform_maintenance", "process_inbox_completions", "process_inbox_failures",
    "purge_orphan_inbox", "recompute_partition_numbers", "recover_dead_letter",
    "release_unprocessed_inbox", "release_unstarted_leases", "renew_leases",
    "store_inbox_messages",
    // Not a redirected function: the cutover's own seeding helper. It copies inbox rows into the
    // side table a bounded slice at a time, because one insert over the whole inbox cannot finish
    // inside the migration's single command once the inbox is large. Listed so this guard stays a
    // statement about everything the cutover defines rather than only the part that moved.
    "wh_seed_inbox_state_batch",
  ];

  /// <summary>
  /// Enumerated functions that deliberately need no rewrite, with the reason. A name belongs here
  /// only when it was checked and found not to touch the moved columns at all.
  /// </summary>
  private static readonly Dictionary<string, string> NEEDS_NO_CHANGE = new(StringComparer.Ordinal) {
    ["commit_handler_batch_bulk"] =
      "matched the enumeration's text search only through a comment mentioning wh_inbox; it has no "
      + "statement against the table",
  };

  /// <summary>
  /// Functions outside the enumeration whose body names wh_inbox and one of the moved columns, reviewed and
  /// found to read that column from wh_inbox_state, the side table the cutover moved it to. The text match
  /// cannot tell <c>ist.error</c> from <c>i.error</c>, so each entry names what it reads where.
  /// </summary>
  private static readonly Dictionary<string, string> READS_THE_MOVED_COLUMN_FROM_THE_SIDE_TABLE = new(StringComparer.Ordinal) {
    ["fetch_inbox_batch_in_stream_order"] =
      "576 (#2551): fetch_inbox_batch's body (230, redirected by 162) under a new name for its new result: status, "
      + "attempts, partition_number, error, processed_at, lease_expiry and instance_id are read from wh_inbox_state (alias ist); "
      + "wh_inbox supplies the message, its priority and its arrival_position, none of which moved",
    ["fetch_inbox_batch_with_derivation_scheme"] =
      "740 (#2633): fetch_inbox_batch_in_stream_order's body (576) under a new name for its new result: status, attempts, "
      + "partition_number, error, processed_at, lease_expiry, instance_id and the new derivation_scheme are read from "
      + "wh_inbox_state (alias ist); wh_inbox supplies the message, its priority and its arrival_position, none of which moved",
    ["_wh_refuse_inbox_derived_id_collisions"] =
      "928 (#2832): reads instance_id, chain_emitted_at, processed_at and attempts from wh_inbox_state (alias ist) and "
      + "completes the refused row there; wh_inbox supplies only message_type and the envelope's derivation fingerprint "
      + "(event_data), none of which moved",
    ["wh_lock_park_inbox_message"] =
      "871 (#2714): reads attempts, instance_id and lease_expiry from wh_inbox_state (alias s) to refund the claim's "
      + "attempt; wh_inbox supplies the message by message_id and its stream_id, message_type, body, priority and "
      + "arrival_position, none of which moved",
    ["wh_lock_park_request"] =
      "882 (#1390): 871's park for a named-lock waiter: reads attempts, instance_id and lease_expiry from wh_inbox_state "
      + "(alias s) to refund the claim's attempt; wh_inbox supplies the message by message_id and its stream_id, message_type, "
      + "body and arrival_position, none of which moved",
    ["wh_reconcile_redelivered_bundle_by_first_hop"] =
      "253 (#1843, #1844): reads error from wh_inbox_state (alias ist) to find the children store_inbox_messages "
      + "refused to restore; wh_inbox supplies only stream_id, scope and message_type, none of which moved",
    ["wh_perform_maintenance"] =
      "310 (#1999): perform_maintenance's body copied whole from 295, so its inbox purges are the ones 162 redirected: "
      + "processed_at, lease_expiry and instance_id are read from wh_inbox_state (alias ist), and wh_inbox is only the row deleted; "
      + "366 bounds the completed purge to a batch picked from wh_inbox_state (alias ist) and reads nothing else",
    ["wh_integrity_record_bundle_answer"] =
      "320 (#2033): judges a bundle at commit with the same child lookup as 253, so it reads error from wh_inbox_state "
      + "(alias ist); wh_inbox supplies only message_id, stream_id, scope and message_type, none of which moved",
    ["wh_integrity_record_bundle_answer_with_heals"] =
      "798 (#2699): wh_integrity_record_bundle_answer's body (530) under a new name for its new result, with the same "
      + "child lookup: it reads error from wh_inbox_state (alias ist); wh_inbox supplies only message_id, stream_id, scope "
      + "and message_type, none of which moved",
    ["wh_integrity_record_bundle_answer_healing_archived"] =
      "855 (#2722): calls 798's answer record, then finds the children the receive refused as archived by reading error "
      + "from wh_inbox_state (alias ist); wh_inbox supplies only message_id, stream_id, scope and message_type, none of "
      + "which moved",
    ["wh_reconcile_redelivered_bundles"] =
      "335 (#2099): the batch form of 253's reconcile, with the same child lookup: it reads error from wh_inbox_state "
      + "(alias ist); wh_inbox supplies only message_id, stream_id, scope and message_type, none of which moved",
    ["wh_reconcile_redelivered_bundle_counting_satisfied"] =
      "454 (#2350): wh_reconcile_redelivered_bundle_by_first_hop with a satisfied count; reads error from wh_inbox_state "
      + "(alias ist) for both the refused and the satisfied children; wh_inbox supplies only message_id, stream_id, scope "
      + "and message_type, none of which moved",
    ["wh_reconcile_redelivered_bundles_counting_satisfied"] =
      "454 (#2350): wh_reconcile_redelivered_bundles with a satisfied count; reads error from wh_inbox_state (alias ist) "
      + "for both the refused and the satisfied children; wh_inbox supplies only message_id, stream_id, scope and "
      + "message_type, none of which moved",
    ["_wh_emit_received_events"] =
      "1142 (#2958): _emit_event_store_chain_for_inbox's body (1053, enumerated and redirected by 162) under a new name, "
      + "which that wrapper and the drain's store pass both call; 1143 and 1144 redefine it: status, attempts, "
      + "failure_reason, error, chain_emitted_at, processed_at, lease_expiry, instance_id and partition_number are read "
      + "from wh_inbox_state (alias ist); wh_inbox (aliases i, bi, src) supplies the message, its body, metadata, scope, "
      + "priority, arrival and source columns, none of which moved",
    ["_wh_hold_back_received_events"] =
      "1801 (#3346): the held-back refund of _wh_emit_received_events (411, 551, 853) as a function of its own: attempts, "
      + "failure_reason, error, processed_at, chain_emitted_at, instance_id and lease_expiry are read from wh_inbox_state "
      + "(alias ist); wh_inbox (alias i) supplies only the source and predecessor columns and received_at, none of which moved",
    ["wh_drop_exhausted_inbox_rows"] =
      "350 (#2117): reads processed_at and attempts from wh_inbox_state (alias s), and in debug mode stamps processed_at "
      + "there; wh_inbox is only the row deleted, matched by message_id, which did not move",
  };

  /// <summary>
  /// Functions that name <c>wh_inbox</c> only by columns the cutover kept, while a moved column's name appears in
  /// the body for another table: each entry says which.
  /// </summary>
  private static readonly Dictionary<string, string> NAMES_THE_INBOX_ONLY_BY_KEPT_COLUMNS = new(StringComparer.Ordinal) {
    ["wh_store_inbox_dead_letters"] =
      "257 (#1885): reads wh_inbox only by message_id (kept) to skip a message already stored; failure_reason, "
      + "attempts and error are the wh_dead_letters columns it writes",
    ["wh_release_dead_lettered_saga_reclaims"] =
      "1333 (#3077): reads processed_at and stream_id from wh_inbox_state (alias ist) to see whether a reclaim trigger "
      + "is still waiting; wh_inbox supplies only message_type, joined by message_id, neither of which moved",
    ["wh_settle_superseded_dead_letters"] =
      "1330 (#3082): reads no table wh_inbox at all; 'wh_inbox' is a wh_dead_letters.source_table value it matches, and "
      + "recovery_status, recovered_at and the rest are wh_dead_letters columns it reads and writes",
    ["wh_refresh_stale_queue_statistics"] =
      "661 (#2611): names wh_inbox only as a table to analyze ('wh_inbox'::REGCLASS) and reads no column of it; "
      + "\"error\" is the v_error variable that carries the ANALYZE failure's message",
  };

  private const string CUTOVER_MIGRATION = "162_InboxWorkStateSideTable";

  /// <summary>
  /// C# lines that name <c>wh_inbox</c> beside a moved column and are nonetheless correct, with the
  /// reason. A line belongs here only when it was read and found not to build SQL over a moved
  /// column. Keyed by file and line content rather than line number, so it cannot rot into
  /// suppressing a different line when the file shifts.
  /// </summary>
  private static readonly (string File, string Contains, string Why)[] REVIEWED_AND_CORRECT = [
    ("DapperWorkCoordinator.cs", "InboxRowsRecomputed = get(\"wh_inbox\")",
      "a result-label lookup, not SQL: recompute_partition_numbers reports its per-table counts "
      + "under the label 'wh_inbox' and that label is unchanged"),
    ("WhizbangModelBuilderExtensions.cs", "entity.ToTable(\"wh_inbox\")",
      "the EF mapping for the message row, whose work-state properties are now explicitly Ignored "
      + "a few lines below"),
  ];

  /// <summary>
  /// Statements whose presence means the script is relying on being one transaction.
  /// </summary>
  private static readonly string[] ATOMIC_ONLY_STATEMENTS = ["LOCK TABLE", "DROP COLUMN"];

  [Test]
  public async Task AScriptThatLocksOrDropsAColumnCarriesNoCommitBoundaryAsync() {
    var offenders = new List<string>();
    foreach (var migration in new PostgresMigrationProvider().GetMigrations()) {
      var relies = ATOMIC_ONLY_STATEMENTS.Any(
        s => migration.Sql.Contains(s, StringComparison.OrdinalIgnoreCase));
      if (relies && migration.Sql.Contains(SchemaCommandBoundary.MARKER, StringComparison.Ordinal)) {
        offenders.Add(migration.Name);
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("a script that takes an explicit table lock or drops a column depends on every "
        + "statement around it committing together. A commit boundary splits it into pieces that "
        + "commit separately, so a lock is released before the work it was protecting finishes and "
        + "a dropped column can be committed while the functions still reading it have not been "
        + "replaced. Move the dependent statements into one script instead of separating them");
  }

  /// <summary>
  /// Every enumerated function is redirected by the cutover migration, and every function the
  /// cutover migration redefines is in the enumeration.
  /// </summary>
  /// <remarks>
  /// <para>
  /// This exists because the enumeration was right and the checklist against it drifted: one of the
  /// twenty-two, <c>perform_maintenance</c>, was never rewritten, and the full suite found it rather
  /// than any review. Comparing the two sets by hand worked once; this makes it not depend on
  /// anyone doing it again.
  /// </para>
  /// <para>
  /// Both directions are asserted, because a function in the migration that is not in the
  /// enumeration is just as wrong as the reverse, and is how a twenty-third function would hide: it
  /// would be quietly redirected without anyone deciding it should be.
  /// </para>
  /// </remarks>
  [Test]
  public async Task TheCutoverRedirectsExactlyTheEnumeratedFunctionsAsync() {
    var cutover = new PostgresMigrationProvider().GetMigrations()
      .FirstOrDefault(m => string.Equals(m.Name, CUTOVER_MIGRATION, StringComparison.Ordinal));

    await Assert.That(cutover).IsNotNull()
      .Because($"{CUTOVER_MIGRATION} carries the column drops and every redirection that has to "
        + "precede them. If it was renamed, rename it here rather than letting this guard pass "
        + "vacuously");

    var redefined = _functionsDefinedIn(cutover!.Sql);
    var expected = ENUMERATED.Where(f => !NEEDS_NO_CHANGE.ContainsKey(f)).ToHashSet(StringComparer.Ordinal);

    var missing = expected.Except(redefined, StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal).ToList();
    await Assert.That(missing).IsEmpty()
      .Because("these functions read a column the cutover drops and are not redirected by it, so "
        + "after the migration their effective definition references a column that no longer "
        + $"exists: {string.Join(", ", missing)}");

    var unexpected = redefined.Except(ENUMERATED, StringComparer.Ordinal)
      .OrderBy(f => f, StringComparer.Ordinal).ToList();
    await Assert.That(unexpected).IsEmpty()
      .Because("the cutover redefines these and the enumeration does not list them, so either the "
        + "enumeration is short or they are being redirected without that being a decision: "
        + $"{string.Join(", ", unexpected)}");
  }

  /// <summary>
  /// No function outside the enumeration reads a column the cutover drops.
  /// </summary>
  /// <remarks>
  /// The guard above compares two lists, so it catches a list drifting from the migration and not a
  /// list that was short to begin with. This one derives its answer from the migrations instead, so
  /// a twenty-third function added next year is caught without anyone updating anything. Comments
  /// are stripped first: the enumeration that produced <c>ENUMERATED</c> was itself wrong twice
  /// because a pattern matched, or stopped at, a word inside a comment.
  /// </remarks>
  [Test]
  public async Task NoUnenumeratedFunctionReadsADroppedColumnAsync() {
    var enumerated = ENUMERATED.ToHashSet(StringComparer.Ordinal);
    var offenders = new SortedSet<string>(StringComparer.Ordinal);

    // LATEST DEFINITION WINS, and modelling that is not a nicety. Migrations supersede each other,
    // so an older definition of a function that has since been rewritten is history rather than a
    // live read path. The first version of this guard flagged notify_instance_owners because its
    // 045 and 130 definitions scan wh_inbox; its current definition (141) does not reference the
    // table at all. A guard that fails on superseded text is a guard somebody disables.
    var latest = new Dictionary<string, (int Order, string Sql)>(StringComparer.Ordinal);
    foreach (var migration in new PostgresMigrationProvider().GetMigrations()) {
      if (string.Equals(migration.Name, CUTOVER_MIGRATION, StringComparison.Ordinal)) {
        continue;
      }
      var order = _migrationOrder(migration.Name);
      var sql = _stripLineComments(migration.Sql);
      foreach (var function in _functionsDefinedIn(sql)) {
        if (!latest.TryGetValue(function, out var held) || order > held.Order) {
          latest[function] = (order, sql);
        }
      }
    }

    // A function a later migration drops is not a read path either: nothing can call it.
    foreach (var migration in new PostgresMigrationProvider().GetMigrations()) {
      var order = _migrationOrder(migration.Name);
      foreach (Match drop in FunctionDrop().Matches(_stripLineComments(migration.Sql))) {
        var dropped = drop.Groups[1].Value;
        if (latest.TryGetValue(dropped, out var held) && order > held.Order) {
          latest.Remove(dropped);
        }
      }
    }

    foreach (var (function, (_, sql)) in latest) {
      if (enumerated.Contains(function) || READS_THE_MOVED_COLUMN_FROM_THE_SIDE_TABLE.ContainsKey(function)
          || NAMES_THE_INBOX_ONLY_BY_KEPT_COLUMNS.ContainsKey(function)) {
        continue;
      }
      var body = _bodyOf(sql, function);
      if (body is null || !_referencesBareInbox(body)) {
        continue;
      }
      if (MOVED_COLUMNS.Any(c => body.Contains(c, StringComparison.Ordinal))) {
        offenders.Add(function);
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("these functions reference wh_inbox together with a column the cutover drops, and "
        + "they are not in the enumeration, so nothing redirects them and their first call after "
        + $"the migration raises undefined_column: {string.Join(", ", offenders)}");
  }

  /// <summary>
  /// The numeric prefix a migration sorts by, so "latest definition wins" is the real ordering
  /// rather than alphabetical (which would put 099 after 100).
  /// </summary>
  private static int _migrationOrder(string name) {
    var underscore = name.IndexOf('_', StringComparison.Ordinal);
    return underscore > 0 && int.TryParse(name[..underscore], out var n) ? n : int.MaxValue;
  }

  private static string _stripLineComments(string sql) =>
    string.Join("\n", sql.Split('\n').Select(line => {
      var i = line.IndexOf("--", StringComparison.Ordinal);
      return i < 0 ? line : line[..i];
    }));

  /// <summary>Function names a script defines, without the schema token.</summary>
  private static HashSet<string> _functionsDefinedIn(string sql) =>
    FunctionDefinition().Matches(sql)
      .Select(m => m.Groups[1].Value)
      .ToHashSet(StringComparer.Ordinal);

  /// <summary>The text of one function definition, from its CREATE to the terminating dollar quote.</summary>
  private static string? _bodyOf(string sql, string function) {
    var m = Regex.Match(
      sql,
      @"CREATE\s+OR\s+REPLACE\s+FUNCTION\s+[^\s.(]+\." + Regex.Escape(function)
        + @"\s*\(.*?\n\$\$",
      RegexOptions.IgnoreCase | RegexOptions.Singleline);
    return m.Success ? m.Value : null;
  }

  /// <summary>
  /// A reference to wh_inbox itself rather than to wh_inbox_state, which shares the prefix.
  /// </summary>
  private static bool _referencesBareInbox(string body) => BareInbox().IsMatch(body);

  /// <summary>wh_inbox itself, not wh_inbox_state, which shares the prefix.</summary>
  [GeneratedRegex(@"\bwh_inbox\b(?!_)")]
  private static partial Regex BareInbox();

  /// <summary>A dropped function's name, without the schema token.</summary>
  [GeneratedRegex(@"DROP\s+FUNCTION\s+(?:IF\s+EXISTS\s+)?[^\s.(]+\.([a-z_][a-z0-9_]*)\s*\(", RegexOptions.IgnoreCase)]
  private static partial Regex FunctionDrop();

  /// <summary>A function definition's name, without the schema token.</summary>
  [GeneratedRegex(@"CREATE\s+OR\s+REPLACE\s+FUNCTION\s+[^\s.(]+\.([a-z_][a-z0-9_]*)\s*\(", RegexOptions.IgnoreCase)]
  private static partial Regex FunctionDefinition();

  /// <summary>
  /// No C# source builds SQL that reads a column the cutover drops from <c>wh_inbox</c>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// This is the guard for the gap that cost the most. The function enumeration was derived from
  /// <c>pg_proc</c>, correctly and completely, and <c>pg_proc</c> is simply not where all of this
  /// system's SQL lives: the coordinators build statements as C# strings. That enumeration was
  /// complete for functions and complete for nothing else, and the question to have asked was
  /// "what reads these columns" rather than "which functions read these columns". A failing test
  /// found it, in <c>CountServiceBacklogAsync</c>, after the columns were already dropped.
  /// </para>
  /// <para>
  /// Derived rather than listed, so a fifteenth file added next year is covered without anyone
  /// updating anything. The same applies when the outbox and perspective-events tables are split:
  /// their C# exposure has to be enumerated from the start rather than discovered this way.
  /// </para>
  /// <para>
  /// Comment-only hits are REPORTED SEPARATELY rather than excluded, because C# comment stripping
  /// is not reliable enough to bet an outage on. A false positive costs a reader ten seconds; a
  /// false negative costs production an outage on first call. The assertion fails only on code
  /// lines, and the comment list is printed so a reader can see what was set aside and why.
  /// </para>
  /// </remarks>
  [Test]
  public async Task NoCSharpSourceReadsADroppedInboxColumnAsync() {
    var root = _repositoryRoot();
    var offenders = new SortedSet<string>(StringComparer.Ordinal);
    var commentOnly = new SortedSet<string>(StringComparer.Ordinal);

    foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)) {
      if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) {
        continue;
      }
      var lines = await File.ReadAllLinesAsync(file);
      for (var i = 0; i < lines.Length; i++) {
        if (!BareInbox().IsMatch(lines[i])) {
          continue;
        }
        // A window rather than the line, because the table name and the column it selects are
        // routinely on different lines of the same string literal.
        var from = Math.Max(0, i - 12);
        var to = Math.Min(lines.Length, i + 25);
        var window = string.Join("\n", lines[from..to]);
        if (!MOVED_COLUMNS.Any(c => window.Contains(c, StringComparison.Ordinal))) {
          continue;
        }
        var trimmed = lines[i].TrimStart();
        var isComment = trimmed.StartsWith("//", StringComparison.Ordinal)
          || trimmed.StartsWith('*');
        var where = $"{Path.GetRelativePath(root, file)}:{i + 1}";
        if (isComment) {
          commentOnly.Add(where);
          continue;
        }
        // A line naming BOTH tables is a deliberate join across the split rather than a statement
        // that was missed, which is the shape every correct rewrite of a mixed predicate takes.
        if (lines[i].Contains("wh_inbox_state", StringComparison.Ordinal)) {
          continue;
        }
        if (REVIEWED_AND_CORRECT.Any(r =>
            file.EndsWith(r.File, StringComparison.Ordinal)
            && lines[i].Contains(r.Contains, StringComparison.Ordinal))) {
          continue;
        }
        offenders.Add($"{where}  {trimmed[..Math.Min(100, trimmed.Length)]}");
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("these C# sources name wh_inbox near a column the cutover drops, so if any of them "
        + "builds SQL over that column it raises undefined_column on its first call in production. "
        + "Point the statement at wh_inbox_state, or if the line is prose that the comment check "
        + "misread, reword it so it does not read as code. Set aside as comments: "
        + $"{string.Join(", ", commentOnly)}. Code lines: {string.Join(" | ", offenders)}");
  }

  /// <summary>
  /// The repository root, found by walking up to the directory holding <c>src</c> and <c>tests</c>.
  /// </summary>
  private static string _repositoryRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !(Directory.Exists(Path.Combine(dir.FullName, "src"))
          && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return dir?.FullName
      ?? throw new InvalidOperationException(
        "could not find the repository root from the test binary location, so this guard cannot "
        + "scan the sources it exists to scan. That is a failure rather than a pass");
  }
}
