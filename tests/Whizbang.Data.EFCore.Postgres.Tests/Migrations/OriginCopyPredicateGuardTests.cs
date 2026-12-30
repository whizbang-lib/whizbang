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

  /// <summary>The key two copies of one composite child share (#3242): an id's composite prefix and ordinal field.</summary>
  private const string KEY = "_wh_composite_child_key";

  /// <summary>Whether a stream holds the origin's positioned copy of the same child by structure (#3242).</summary>
  private const string TWIN = "_wh_origin_child_twin_held";

  /// <summary>The guard that the rest of a duplicate's composite is settled (#3242).</summary>
  private const string SETTLED = "_wh_composite_children_settled";

  /// <summary>An id's first 23 hex digits taken as text: its composite prefix and ordinal field.</summary>
  [GeneratedRegex(@"left\(\s*replace\(\s*[\w.]+::text\s*,\s*'-'\s*,\s*''\s*\)\s*,\s*23\s*\)", RegexOptions.IgnoreCase)]
  private static partial Regex ChildKey();

  /// <summary>
  /// #3242 (gravity): a legacy child beside the origin's copy of the same child is a duplicate by structure (same stream,
  /// composite prefix, ordinal field and type). The key two copies of one child share is taken in one place,
  /// <c>_wh_composite_child_key</c>; the one origin copy predicate compares it, with its guard that the rest of the
  /// composite is settled, so the rule, the cleanup and the identification gain it together; and the guard's own twin check
  /// reads the same key. A second function taking an id's prefix and ordinal field is a second copy, and fails here.
  /// </summary>
  [Test]
  public async Task TheStructureOfADuplicate_IsWrittenOnce_AndTheOriginCopyPredicateReadsItWithItsGuardAsync() {
    var latest = _latest(_migrations());

    List<string> writesIt = [.. latest.Where(f => ChildKey().IsMatch(f.Value)).Select(f => f.Key).Order(StringComparer.Ordinal)];
    List<string> skipsIt = [.. new[] { PREDICATE, TWIN }.Where(f => !latest.TryGetValue(f, out var body) || !body.Contains(KEY + "(", StringComparison.Ordinal))];

    await Assert.That(writesIt).IsEquivalentTo([KEY])
      .Because("the key two copies of one composite child share is taken once: " + string.Join(", ", writesIt));
    await Assert.That(skipsIt).IsEmpty()
      .Because("the origin copy predicate and the twin check compare the one key: " + string.Join(", ", skipsIt));
    await Assert.That(latest[PREDICATE]).Contains(SETTLED + "(")
      .Because("the origin copy predicate the rule, the cleanup and the identification read takes the structural proof with its guard");
  }

  /// <summary>An eligibility rule a fold or a count is written through, any version (constants.txt).</summary>
  [GeneratedRegex(@"__(?:DIGEST_ELIGIBLE|INTEGRITY_COUNTED)(?:_V\d+)?__\(")]
  private static partial Regex EligibilityRule();

  /// <summary>
  /// #3244 (gravity): the identification of legacy composite children counts only what integrity counts, through the rule
  /// the epoch fold itself is written through, never a copy of it: an audit event, an event delivered at most once or an
  /// ephemeral one is not compared, so it is not a legacy child to report. The fold reads its buckets through
  /// <c>_wh_read_epoch_buckets</c>. If the fold's rule changes, this fails until the report reads the same one.
  /// </summary>
  [Test]
  public async Task TheLegacyChildrenReport_CountsByTheEpochFoldsOwnRuleAsync() {
    var latest = _latest(_migrations());

    List<string> fold = [.. EligibilityRule().Matches(latest["_wh_read_epoch_buckets"]).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)];
    List<string> report = [.. EligibilityRule().Matches(latest["wh_legacy_composite_children"]).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)];

    await Assert.That(fold).IsNotEmpty().Because("precondition: the epoch fold names its rule, or the guard would compare nothing");
    await Assert.That(report).IsEquivalentTo(fold)
      .Because("the report's held read counts by the epoch fold's rule: " + string.Join(", ", report));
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
