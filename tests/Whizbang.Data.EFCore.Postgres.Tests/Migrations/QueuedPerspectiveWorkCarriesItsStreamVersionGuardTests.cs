// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #2800: a queued perspective work row carries its event's stream version (<c>wh_perspective_events.stream_version</c>),
/// and the claim orders and blocks a stream's work by it, the id only as the last tie-break. Two things keep that copy
/// true, and each is read from every function's latest definition, found by what the function does, so a new one is
/// covered without being listed:
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>every function that queues perspective work writes the version in the same <c>INSERT</c> (a row without one is
/// claimed before every versioned row of its stream, which is right only for a row an older instance wrote);</item>
/// <item>every function that renumbers events (<c>UPDATE wh_event_store ... SET version</c>) updates the queued copies
/// too, or the claim would order the stream by versions the store no longer holds.</item>
/// </list>
/// The one-shot repairs that run once, inside the migration that defines them, and queue only a rewind's trigger are
/// allowed by name with their reason; an allowance that matches nothing fails, so the list cannot go stale.
/// </remarks>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/922_QueuedPerspectiveWorkCarriesItsStreamVersion.sql</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class QueuedPerspectiveWorkCarriesItsStreamVersionGuardTests {
  // The column list of an insert into the perspective work queue.
  [GeneratedRegex(@"INSERT INTO __SCHEMA__\.wh_perspective_events(?:\s+AS\s+\w+)?\s*\(([^)]*)\)", RegexOptions.IgnoreCase)]
  private static partial Regex QueuesWork();

  // An update of the event store that assigns the version column itself (origin_stream_version is another column).
  [GeneratedRegex(@"UPDATE __SCHEMA__\.wh_event_store(?:\s+(?!SET\b)\w+)?\s+SET\s+(?:(?!\bWHERE\b|;).)*?(?<![\w.])(?:\w+\.)?version\s*=",
    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
  private static partial Regex RenumbersEvents();

  // An update of the queued work that assigns its stream version.
  [GeneratedRegex(@"UPDATE __SCHEMA__\.wh_perspective_events(?:\s+(?!SET\b)\w+)?\s+SET\s+(?:(?!\bWHERE\b|;).)*?\bstream_version\s*=",
    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
  private static partial Regex KeepsTheQueuedCopy();

  [GeneratedRegex(@"--[^\r\n]*")]
  private static partial Regex LineComment();

  [GeneratedRegex(@"\bstream_version\b")]
  private static partial Regex NamesTheVersion();

  /// <summary>The functions allowed to queue work without the version, each with why.</summary>
  private static readonly (string Function, string Reason)[] _oneShotRepairs = [
    ("_wh_repair_unreplayable_rewinds",
      "600's one-shot repair, run once by the migration that defines it: it queues a rewind's floor, and a row without a "
      + "version is claimed first in its stream, where a rewind's trigger belongs"),
    ("_wh_repair_rewinds_from_unread_events",
      "660's one-shot repair, run once by the migration that defines it, queuing a rewind's floor as 600's does"),
    ("wh_queue_unreachable_rewinds",
      "466's one-shot repair, run once by the migration that defines it, queuing the trigger of a rewind nothing would reach"),
    ("wh_settle_id_ordered_rewind_flags",
      "455's one-shot repair, run once by the migration that defines it, queuing the trigger of a rewind it re-walks"),
  ];

  [Test]
  public async Task EveryFunctionThatQueuesPerspectiveWork_WritesItsEventsStreamVersionAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));
    var queuing = functions.Where(f => QueuesWork().IsMatch(f.Value)).Select(f => f.Key).ToList();

    foreach (var expected in new[] {
        // #2958: the inbox chain queues through its body, _wh_emit_received_events, which the wrapper and the drain call.
        "_emit_event_store_chain", "_wh_emit_received_events", "store_perspective_events",
        "_wh_rewind_perspectives_from", "wh_resequence_stream_by_rule" }) {
      await Assert.That(queuing).Contains(expected).Because($"precondition: {expected} queues perspective work");
    }

    var missing = _withoutTheVersion(functions).Where(f => _oneShotRepairs.All(a => a.Function != f)).ToList();
    var stale = _oneShotRepairs.Where(a => !_withoutTheVersion(functions).Contains(a.Function)).Select(a => a.Function).ToList();

    await Assert.That(missing).IsEmpty()
      .Because("a queued row without its event's stream version is claimed before every versioned row of its stream: "
        + string.Join(" | ", missing));
    await Assert.That(stale).IsEmpty()
      .Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task EveryFunctionThatRenumbersEvents_KeepsTheQueuedCopiesOfTheirVersionsAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));
    var renumbering = functions.Where(f => RenumbersEvents().IsMatch(f.Value)).Select(f => f.Key).ToList();

    await Assert.That(renumbering).Contains("wh_resequence_stream_by_rule").Because("precondition: the re-sequence renumbers a stream");
    await Assert.That(renumbering).Contains("wh_refile_events").Because("precondition: the refile renumbers the streams it moves events between");

    var stale = renumbering.Where(f => !KeepsTheQueuedCopy().IsMatch(functions[f])).ToList();
    await Assert.That(stale).IsEmpty()
      .Because("these renumber events and leave their queued work at the old versions, so the claim orders the stream by "
        + "versions the store no longer holds: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task TheGuards_FlagWhatTheyGuard_AndPassWhatKeepsTheCopyAsync() {
    var functions = _latestDefinitions([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_probe_queues(p UUID) RETURNS void AS $$
        BEGIN
          -- INSERT INTO __SCHEMA__.wh_perspective_events (stream_version) in a comment is not code
          INSERT INTO __SCHEMA__.wh_perspective_events (event_work_id, stream_id, event_id) VALUES (p, p, p);
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_probe_queues_versioned(p UUID) RETURNS void AS $$
        BEGIN
          INSERT INTO __SCHEMA__.wh_perspective_events (event_work_id, stream_id, event_id, stream_version) VALUES (p, p, p, 1);
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_probe_renumbers(p UUID) RETURNS void AS $$
        BEGIN
          UPDATE __SCHEMA__.wh_event_store es SET version = -es.version - 1 WHERE es.stream_id = p;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_probe_renumbers_and_keeps(p UUID) RETURNS void AS $$
        BEGIN
          UPDATE __SCHEMA__.wh_event_store SET stream_id = p, version = 3 WHERE event_id = p;
          UPDATE __SCHEMA__.wh_perspective_events pe SET stream_version = 3 WHERE pe.event_id = p;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_probe_origin_only(p UUID) RETURNS void AS $$
        BEGIN
          UPDATE __SCHEMA__.wh_event_store es SET origin_stream_version = 4 WHERE es.event_id = p;
        END;
        $$ LANGUAGE plpgsql;
        """),
    ]);

    await Assert.That(_withoutTheVersion(functions)).IsEquivalentTo(["wh_probe_queues"])
      .Because("an insert that names no stream_version is flagged, one that names it is not, and a comment is not code");
    var renumbering = functions.Where(f => RenumbersEvents().IsMatch(f.Value)).Select(f => f.Key).Order(StringComparer.Ordinal).ToList();
    await Assert.That(renumbering).IsEquivalentTo(["wh_probe_renumbers", "wh_probe_renumbers_and_keeps"])
      .Because("assigning version renumbers; assigning origin_stream_version does not");
    await Assert.That(renumbering.Where(f => !KeepsTheQueuedCopy().IsMatch(functions[f])).ToList()).IsEquivalentTo(["wh_probe_renumbers"])
      .Because("a renumber that also sets the queued rows' stream_version keeps the copy");
  }

  private static List<string> _withoutTheVersion(Dictionary<string, string> functions) => [
    .. functions
      .Where(f => QueuesWork().Matches(f.Value).Any(m => !NamesTheVersion().IsMatch(m.Groups[1].Value)))
      .Select(f => f.Key)
      .Order(StringComparer.Ordinal),
  ];

  private static Dictionary<string, string> _latestDefinitions(IEnumerable<(string Name, string Sql)> migrations) =>
    MigrationFunctionBodies.LastWord(migrations.Select(m => (m.Name, LineComment().Replace(m.Sql, ""))))
      .ToDictionary(f => f.Key, f => f.Value.NormalizedBody, StringComparer.Ordinal);

  // The up migrations only: a .down.sql restores an earlier word and is never the latest definition.
  private static IEnumerable<(string Name, string Sql)> _migrations(string directory) =>
    Directory.EnumerateFiles(directory, "*.sql")
      .Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
      .Order(MigrationFileOrder.Instance)
      .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

  private static string _migrationsDirectory() =>
    Path.Combine(_repositoryRoot(), "src", "Whizbang.Data.Postgres", "Migrations");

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
