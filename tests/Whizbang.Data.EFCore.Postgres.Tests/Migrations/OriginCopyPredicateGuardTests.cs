// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3184 (gravity): whether a stream holds the origin's copy of an event (a positioned event of the same origin and type,
/// other than it, with the same body) is decided in one place, <c>_wh_origin_copy_held</c>. The #2818 rule that excludes a
/// duplicate after the origin answers it unknown, the selection the operator's cleanup queues, and the identification of
/// legacy composite children each call it, so the cleanup excludes now exactly what the rule would after its re-asks. A
/// second function comparing two events' bodies is a second copy of the predicate, and fails here. Each check reads each
/// function's latest definition across the migrations, comments removed.
/// </summary>
/// <docs>resilience/legacy-composite-children#one-predicate</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1400_LegacyCompositeChildrenAreIdentifiedAndTheirDuplicatesClearedNow.sql</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class OriginCopyPredicateGuardTests {
  private const string PREDICATE = "_wh_origin_copy_held";

  /// <summary>Every reader of the predicate: the #2818 rule, the cleanup's selection and the identification.</summary>
  private static readonly string[] _readers = [
    "wh_origin_position_resolve_unknown", "wh_integrity_exclusion_select", "wh_legacy_composite_children",
  ];

  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex LineComment();

  /// <summary>Two events' bodies compared: the heart of the predicate.</summary>
  [GeneratedRegex(@"\w+\.event_data\s*=\s*\w+\.event_data", RegexOptions.IgnoreCase)]
  private static partial Regex BodyEquality();

  [Test]
  public async Task TheOriginCopyPredicate_IsWrittenOnce_AndTheRuleTheCleanupAndTheIdentificationCallItAsync() {
    var latest = _latest(_migrations());
    await Assert.That(_readers.Where(f => !latest.ContainsKey(f))).IsEmpty()
      .Because("precondition: every reader named is still defined, or the guard would pass by reading nothing");

    List<string> writesIt = [.. latest.Where(f => _writes(f.Value)).Select(f => f.Key).Order(StringComparer.Ordinal)];
    List<string> skipsIt = [.. _readers.Where(f => !latest[f].Contains(PREDICATE + "(", StringComparison.Ordinal))];

    await Assert.That(writesIt).IsEquivalentTo([PREDICATE])
      .Because("whether a stream holds the origin's copy is decided once, so the rule and the cleanup cannot drift apart: "
        + string.Join(", ", writesIt));
    await Assert.That(skipsIt).IsEmpty()
      .Because("the rule, the cleanup's selection and the identification each read the one predicate: " + string.Join(", ", skipsIt));
  }

  [Test]
  public async Task TheGuard_FlagsASecondCopyOfThePredicate_AndNotACommentAsync() {
    var probe = _latest([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.a_second_copy() RETURNS boolean AS $$
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body eb JOIN __SCHEMA__.wh_event_body cb ON cb.event_data = eb.event_data)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.names_it_in_a_comment() RETURNS boolean AS $$
          -- cb.event_data = eb.event_data
          SELECT true
        $$ LANGUAGE sql;
        """),
    ]);

    await Assert.That(probe.Where(f => _writes(f.Value)).Select(f => f.Key).ToList()).IsEquivalentTo(["a_second_copy"]);
  }

  private static bool _writes(string body) => BodyEquality().IsMatch(body);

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
