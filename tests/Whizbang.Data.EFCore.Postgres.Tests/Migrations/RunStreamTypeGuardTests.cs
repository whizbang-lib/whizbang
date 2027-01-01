// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3359: the type the lifecycle ledger recorded a stream as is never by itself a reason to destroy it, because a run whose
/// first stored event was an item event is recorded as an item. What a stream is, is decided by one function,
/// <c>_wh_correct_run_stream_types</c>, and every path that chooses streams by their recorded type and ends, cuts or
/// schedules them calls it. The paths are found by machine: each function's latest definition that reads
/// <c>stream_type</c> and also reads or writes a stream's disposition time, seals a stream, or deletes from
/// <c>wh_event_store</c>, and each that calls the unchecked pick, must call the function or be named below with the reason.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1790_ARunIsNeverEndedByAnotherTypesPolicy.sql</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class RunStreamTypeGuardTests {
  private const string RULE = "__SCHEMA__._wh_correct_run_stream_types(";
  private const string UNCHECKED_PICK = "__SCHEMA__._wh_pick_policy_streams(";

  private static readonly Dictionary<string, string> _exempt = new(StringComparer.Ordinal) {
    ["_wh_correct_run_stream_types"] = "the rule itself",
    ["_wh_pick_policy_streams"] = "the unchecked pick; every caller has to check what it returns, which this guard asks of each",
    ["wh_stream_policy_backlog"] = "counts streams for a gauge: it is read only and answers with a number, never with a stream",
    ["wh_archive_stream"] = "archives the stream it is given and only writes the type of a stream that has no ledger row",
    ["wh_finalize_stream"] = "an application's explicit seal of the stream it names; it only writes the type of a stream that has no ledger row, "
      + "and the disposition of the sealed stream is decided by wh_due_stream_dispositions",
  };

  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex LineComment();

  [GeneratedRegex(@"\bstream_type\b", RegexOptions.IgnoreCase)]
  private static partial Regex ReadsTheType();

  [GeneratedRegex(@"\bdisposition_due_at\b|DELETE\s+FROM\s+__SCHEMA__\.wh_event_store\b|(?<![.\w])sealed_at\s*=(?!\s*(?:COALESCE|NULL)\b)", RegexOptions.IgnoreCase)]
  private static partial Regex EndsAStream();

  [Test]
  public async Task NoDestructionPath_TakesAStreamByItsRecordedTypeAloneAsync() {
    var latest = _latest(_migrations());

    await Assert.That(latest.Count).IsGreaterThan(100).Because("precondition: the scan read the migrations' functions");
    foreach (var path in (string[])["wh_stream_policy_candidates", "wh_unclosed_run_candidates", "wh_due_stream_dispositions"]) {
      await Assert.That(_paths(latest)).Contains(path).Because("precondition: the shapes find the paths that choose by type");
    }
    // The seal chooses nothing by type, so no shape finds it, but it is what an older instance has to get past.
    await Assert.That(latest["wh_seal_stream_if_unchanged"]).Contains(RULE);

    var offenders = _offenders(latest);

    await Assert.That(offenders).IsEmpty()
      .Because("a path that trusts the recorded type destroys a run that was recorded as an item: " + string.Join("; ", offenders));
  }

  [Test]
  public async Task TheGuard_FlagsAPathThatTrustsTheRecordedType_AndAStaleExemptionAsync() {
    var offenders = _offenders(_latest([("001_a.sql", """
      CREATE OR REPLACE FUNCTION __SCHEMA__.wh_trusting(p UUID) RETURNS void AS $$
      BEGIN
        -- __SCHEMA__._wh_correct_run_stream_types( in a comment does not count
        DELETE FROM __SCHEMA__.wh_event_store es USING __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = es.stream_id AND l.stream_type = 'x';
      END;
      $$ LANGUAGE plpgsql;
      CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unchecked() RETURNS void AS $$
      BEGIN
        PERFORM 1 FROM __SCHEMA__._wh_pick_policy_streams(NULL);
      END;
      $$ LANGUAGE plpgsql;
      CREATE OR REPLACE FUNCTION __SCHEMA__.wh_checking(p UUID) RETURNS void AS $$
      BEGIN
        PERFORM 1 FROM __SCHEMA__._wh_correct_run_stream_types(ARRAY[p], NULL);
        UPDATE __SCHEMA__.wh_stream_lifecycle l SET disposition_due_at = NULL WHERE l.stream_type = 'x';
      END;
      $$ LANGUAGE plpgsql;
      CREATE OR REPLACE FUNCTION __SCHEMA__.wh_archive_stream(p UUID) RETURNS void AS $$
      BEGIN
        PERFORM 1;
      END;
      $$ LANGUAGE plpgsql;
      """)]));

    await Assert.That(offenders).IsEquivalentTo([
      "wh_trusting: ends or schedules streams by their recorded type without asking what they are",
      "wh_unchecked: ends or schedules streams by their recorded type without asking what they are",
      "wh_archive_stream: exempt, but it no longer needs to be",
    ]);
  }

  private static List<string> _paths(IReadOnlyDictionary<string, string> latest) => [.. latest
    .Where(f => (ReadsTheType().IsMatch(f.Value) && EndsAStream().IsMatch(f.Value)) || f.Value.Contains(UNCHECKED_PICK, StringComparison.Ordinal))
    .Select(f => f.Key)
    .Order(StringComparer.Ordinal)];

  private static List<string> _offenders(IReadOnlyDictionary<string, string> latest) {
    var paths = _paths(latest);
    return [
      .. paths.Where(name => !_exempt.ContainsKey(name) && !latest[name].Contains(RULE, StringComparison.Ordinal))
        .Select(name => $"{name}: ends or schedules streams by their recorded type without asking what they are"),
      .. _exempt.Keys.Where(name => latest.ContainsKey(name) && !paths.Contains(name))
        .Select(name => $"{name}: exempt, but it no longer needs to be"),
    ];
  }

  private static Dictionary<string, string> _latest(IEnumerable<(string Name, string Sql)> migrations) =>
    MigrationFunctionBodies.LastWord(migrations.Select(m => (m.Name, LineComment().Replace(m.Sql, ""))))
      .ToDictionary(f => f.Key, f => f.Value.NormalizedBody, StringComparer.Ordinal);

  private static IEnumerable<(string Name, string Sql)> _migrations() =>
    Directory.EnumerateFiles(Path.Combine(_repositoryRoot(), "src", "Whizbang.Data.Postgres", "Migrations"), "*.sql")
      .Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
      .Order(MigrationFileOrder.Instance)
      .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

  private static string _repositoryRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !(Directory.Exists(Path.Combine(dir.FullName, "src")) && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return dir?.FullName ?? throw new InvalidOperationException("could not find the repository root, so the guard cannot scan what it guards");
  }
}
