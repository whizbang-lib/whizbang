// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #2802: a stream restored for the appends waiting on it is not archived, cut or ended until they are replayed. The rule
/// is one function, <c>_wh_stream_awaits_replay</c>, and every path that removes a stream's events or decides whether a
/// stream may go reads it. The paths are found by machine, never listed by hand: each function's latest definition that
/// deletes from <c>wh_event_store</c>, and each that applies the destruction gates (a perspective's unprocessed work and an
/// active destruction hold), must call the rule or be named below with the reason it does not need to.
/// </summary>
/// <remarks>
/// Comments are removed before the check, so a comment that names the rule never satisfies it. A function on the exempt
/// list that no longer matches either shape fails the guard too, so the list cannot outlive what it excuses.
/// </remarks>
/// <docs>fundamentals/events/archive-store#restore-requests</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/900_ARestoredStreamWaitsForItsReplay.sql</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class RestoreWaitGuardTests {
  private const string RULE = "__SCHEMA__._wh_stream_awaits_replay(";

  /// <summary>The functions that match a shape but never archive, cut or end a stream an append waits on, and why.</summary>
  private static readonly Dictionary<string, string> _exempt = new(StringComparer.Ordinal) {
    ["wh_purge_streams"] = "an explicit purge (IStreamPurger, a fan-out refile): the operator's call, and the way out of a held "
      + "stream; the end-of-life purge reads the rule through readiness and the saga reclaim reads it itself before calling it",
    ["wh_reap_superseded_events"] = "rule-shaped: removes superseded copies of a key and keeps the newest, so no stream ends",
    ["prune_ancient_ephemeral_pointers"] = "rule-shaped: ephemeral events only, which an append never waits on",
    ["wh_remove_rewind_lifecycle_events_batch"] = "rule-shaped: the rewind's own lifecycle markers, not a stream's history",
    ["wh_retire_event_types"] = "an operator retiring a type by name, across streams; no stream is archived or ended",
    ["wh_perform_maintenance"] = "purges finished work rows, never a stream's events",
  };

  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex LineComment();

  [GeneratedRegex(@"DELETE\s+FROM\s+__SCHEMA__\.wh_event_store\b", RegexOptions.IgnoreCase)]
  private static partial Regex DeletesEvents();

  [GeneratedRegex(@"__SCHEMA__\.wh_event_destruction_hold\b", RegexOptions.IgnoreCase)]
  private static partial Regex ReadsTheHold();

  [GeneratedRegex(@"processed_at\s+IS\s+NULL", RegexOptions.IgnoreCase)]
  private static partial Regex ReadsUnprocessedWork();

  [Test]
  public async Task EveryPathThatArchivesCutsOrEndsAStream_ReadsTheRestoreWaitRuleAsync() {
    var latest = _latest(_migrations());
    var paths = _paths(latest);

    await Assert.That(latest.Count).IsGreaterThan(100)
      .Because("precondition: the scan read the migrations' functions, or it would pass by reading nothing");
    await Assert.That(paths).Contains("wh_archive_stream").Because("precondition: the shapes find the archive");
    await Assert.That(paths).Contains("wh_truncate_stream_prefix");
    await Assert.That(paths).Contains("wh_stream_disposition_readiness");
    await Assert.That(paths).Contains("wh_due_stream_dispositions");
    await Assert.That(paths).Contains("wh_reclaim_closed_saga_run");

    var offenders = _offenders(latest);

    await Assert.That(offenders).IsEmpty()
      .Because("a path that skips the rule archives a stream restored for its waiting appends: " + string.Join("; ", offenders));
  }

  [Test]
  public async Task TheGuard_FlagsAPathThatSkipsTheRule_AndAStaleExemption_AndPassesOneThatReadsItAsync() {
    var probe = _latest([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_archive_stream(p UUID) RETURNS void AS $$
        BEGIN
          -- __SCHEMA__._wh_stream_awaits_replay( in a comment does not count
          DELETE FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_truncate_stream_prefix(p UUID) RETURNS void AS $$
        BEGIN
          IF __SCHEMA__._wh_stream_awaits_replay(p) THEN RETURN; END IF;
          DELETE FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_readiness_probe(p UUID) RETURNS void AS $$
        BEGIN
          PERFORM 1 FROM __SCHEMA__.wh_perspective_events pe WHERE pe.processed_at IS NULL;
          PERFORM 1 FROM __SCHEMA__.wh_event_destruction_hold h;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_perform_maintenance() RETURNS void AS $$
        BEGIN
          PERFORM 1;
        END;
        $$ LANGUAGE plpgsql;
        """),
    ]);

    var offenders = _offenders(probe);

    await Assert.That(offenders).Contains("wh_archive_stream: removes or gates a stream's events without the restore wait rule");
    await Assert.That(offenders).Contains("wh_readiness_probe: removes or gates a stream's events without the restore wait rule")
      .Because("a function applying the destruction gates decides whether a stream may go, whatever it is called");
    await Assert.That(offenders).Contains("wh_perform_maintenance: exempt, but it no longer removes or gates a stream's events");
    await Assert.That(offenders.Any(o => o.StartsWith("wh_truncate_stream_prefix", StringComparison.Ordinal))).IsFalse();
  }

  // Every function that removes a stream's events or applies the destruction gates.
  private static List<string> _paths(IReadOnlyDictionary<string, string> latest) =>
    [.. latest
      .Where(f => DeletesEvents().IsMatch(f.Value) || (ReadsTheHold().IsMatch(f.Value) && ReadsUnprocessedWork().IsMatch(f.Value)))
      .Select(f => f.Key)
      .Order(StringComparer.Ordinal)];

  private static List<string> _offenders(IReadOnlyDictionary<string, string> latest) {
    var paths = _paths(latest);
    var offenders = paths
      .Where(name => !_exempt.ContainsKey(name) && !latest[name].Contains(RULE, StringComparison.Ordinal))
      .Select(name => $"{name}: removes or gates a stream's events without the restore wait rule")
      .ToList();
    offenders.AddRange(_exempt.Keys
      .Where(name => latest.ContainsKey(name) && !paths.Contains(name))
      .Select(name => $"{name}: exempt, but it no longer removes or gates a stream's events"));
    return offenders;
  }

  /// <summary>Each function's latest definition, comments removed before the whitespace is normalized.</summary>
  private static Dictionary<string, string> _latest(IEnumerable<(string Name, string Sql)> migrations) =>
    MigrationFunctionBodies.LastWord(migrations.Select(m => (m.Name, LineComment().Replace(m.Sql, ""))))
      .ToDictionary(f => f.Key, f => f.Value.NormalizedBody, StringComparer.Ordinal);

  private static IEnumerable<(string Name, string Sql)> _migrations() {
    var directory = Path.Combine(_repositoryRoot(), "src", "Whizbang.Data.Postgres", "Migrations");
    return Directory.EnumerateFiles(directory, "*.sql")
      .Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
      .Order(StringComparer.Ordinal)
      .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));
  }

  /// <summary>The repository root, found by walking up to the directory holding <c>src</c> and <c>tests</c>.</summary>
  private static string _repositoryRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !(Directory.Exists(Path.Combine(dir.FullName, "src"))
          && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return dir?.FullName
      ?? throw new InvalidOperationException("could not find the repository root, so the guard cannot scan what it guards");
  }
}
