// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3156: whether a collective's apply has passed a record is decided by one implementation in each language:
/// <c>wh_collective_apply_passed</c> in SQL and <c>CollectiveApplyReach.Passed</c> in C#. The rule (the apply completed,
/// or the record's id sorts at or below the apply's <c>through_id</c> in uuid order, which is the ids' text order) was
/// written three times: in the replay's reach, in the catch-up's pending applies, and in a departure's unfinished
/// collectives. This reads every function's latest definition and the C# that reads an apply's progress, and fails on any
/// other site that compares a record with <c>through_id</c>.
/// </summary>
/// <remarks>
/// The three are held to one answer by
/// <c>CollectiveApplyPassedAgreementTests.ThePassedRule_InTheReachTheCatchUpAndTheDeparture_AgreesOverGeneratedRecordsAsync</c>.
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1440_ACollectiveApplysReachIsDecidedOnce.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveApplyReach.cs</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class CollectiveApplyPassedGuardTests {
  /// <summary>The one SQL implementation.</summary>
  private const string SQL_RULE = "wh_collective_apply_passed";

  /// <summary>The file holding the one C# implementation.</summary>
  private const string CSHARP_RULE = "CollectiveApplyReach.cs";

  // A record compared with an apply's through_id, either way round. `->`, `=>` and `<>` are not comparisons of order.
  [GeneratedRegex(@"\bthrough_id\s*(?:<=|>=|<(?!>)|>)|(?<![-=<>])(?:<=|>=|<(?![>=])|>(?!=))\s*[\w.(\s]{0,40}?\bthrough_id\b", RegexOptions.IgnoreCase)]
  private static partial Regex ThroughCompared();

  // C#: a row id compared with an apply's through id, in code or in SQL a driver builds.
  [GeneratedRegex(@"\b(?:CompareOrdinal|CompareTo)\s*\([^;]*\bThrough\b|\bThrough\b\s*(?:<=|>=|<|>)"
    + @"|\bthrough_id\s*(?:<=|>=|<(?!>)|>)|(?<![-=<>])(?:<=|>=|<(?![>=])|>(?!=))\s*[\w.(\s]{0,40}?\bthrough_id\b")]
  private static partial Regex CSharpThroughCompared();

  // A call of the one implementation.
  [GeneratedRegex(@"\bwh_collective_apply_passed\(")]
  private static partial Regex RuleAsked();

  /// <summary>SQL sites allowed by exact text: the function, the text, and why it is not a second rule.</summary>
  private static readonly (string Where, string Text, string Reason)[] _allowedSql = [];

  /// <summary>C# sites allowed by exact text: the file, the text, and why it is not a second rule.</summary>
  private static readonly (string Where, string Text, string Reason)[] _allowedCSharp = [
    ("CollectiveApplyProgress.cs", "AND id > COALESCE((SELECT through_id FROM wb_start)",
      "the sink's batch walk: it takes the rows after through_id in id order, and the id it reaches is what through_id "
      + "records. It defines the order the rule reads; an index range, never a decision about one record"),
  ];

  [Test]
  public async Task NoSqlFunction_DecidesWhetherAnApplyPassedARecordInline_OutsideTheOneImplementationAsync() {
    var functions = OneImplementationScan.LatestDefinitions();
    await Assert.That(functions.Keys).Contains(SQL_RULE).Because("precondition: the one implementation is defined");
    await Assert.That(functions.Keys).Contains("_wh_collective_depart").Because("precondition: the departure is among the functions read");

    var findings = OneImplementationScan.SqlFindings(functions.Where(f => f.Key != SQL_RULE), ThroughCompared());
    var (offenders, stale) = OneImplementationScan.Judge(findings, _allowedSql);

    await Assert.That(offenders).IsEmpty()
      .Because($"these decide whether an apply passed a record inline; call {SQL_RULE} instead: " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty().Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task NoCSharpPath_DecidesWhetherAnApplyPassedARecord_OutsideTheOneImplementationAsync() {
    var files = OneImplementationScan.CSharpFiles(
      "src/Whizbang.Data.Postgres", "src/Whizbang.Data.EFCore.Postgres", "src/Whizbang.Data.Dapper.Postgres",
      "src/Whizbang.Core/Perspectives", "src/Whizbang.Core/Workers");
    await Assert.That(files.Select(Path.GetFileName)).Contains(CSHARP_RULE)
      .Because("precondition: the scan reads the reach, or it is not reading what it guards");

    var findings = new List<(string Where, string Text)>();
    foreach (var file in files.Where(f => Path.GetFileName(f) != CSHARP_RULE)) {
      findings.AddRange(OneImplementationScan.CSharpFindings(Path.GetFileName(file), await File.ReadAllLinesAsync(file), CSharpThroughCompared()));
    }
    var (offenders, stale) = OneImplementationScan.Judge(findings, _allowedCSharp);

    await Assert.That(offenders).IsEmpty()
      .Because($"these decide whether an apply passed a record outside {CSHARP_RULE}: " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty().Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task TheReachTheCatchUpAndTheDeparture_EachReadTheOneImplementationAsync() {
    var functions = OneImplementationScan.LatestDefinitions();
    var root = OneImplementationScan.RepositoryRoot();
    var stamps = await File.ReadAllTextAsync(Path.Combine(root, "src", "Whizbang.Data.Postgres", "Collective", "CollectiveStamps.cs"));
    var reach = await File.ReadAllTextAsync(Path.Combine(root, "src", "Whizbang.Data.Postgres", "Collective", CSHARP_RULE));

    await Assert.That(RuleAsked().Count(functions["_wh_collective_depart"])).IsEqualTo(2)
      .Because("the departure's unfinished collectives and its passed-over check both ask the one implementation");
    await Assert.That(stamps).Contains($"\"{SQL_RULE}\"").Because("the catch-up's pending applies ask the one implementation");
    await Assert.That(reach).Contains("return Passed(").Because("the replay's reach asks the one C# implementation");
  }

  [Test]
  public async Task TheGuard_FlagsEachWayOfComparingARecordWithThroughId_AndPassesTheOneImplementationAsync() {
    var functions = OneImplementationScan.LatestDefinitions([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unfinished(p_row UUID) RETURNS BOOLEAN AS $$
          -- p.through_id < p_row in a comment is not code
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p WHERE p.through_id < p_row)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reached(p_row UUID) RETURNS BOOLEAN AS $$
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p WHERE p_row <= p.through_id)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_asks(p_row UUID) RETURNS BOOLEAN AS $$
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p
                         WHERE __SCHEMA__.wh_collective_apply_passed(p.completed, p.through_id, p_row)
                           AND p.stamped_through_id IS NOT DISTINCT FROM p.through_id AND p.scope ->> 'x' IS NULL)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_apply_passed(p_completed BOOLEAN, p_through_id UUID, p_row_id UUID)
        RETURNS BOOLEAN AS $$
          SELECT p_completed OR COALESCE(p_through_id >= p_row_id, FALSE)
        $$ LANGUAGE sql IMMUTABLE;
        """),
    ]);
    string[] csharp = [
      "return string.CompareOrdinal(rowId.ToString(\"D\"), entry.Through.ToString()) <= 0;",
      "var reached = entry.Through >= rowId;",
      "+ \"AND (p.completed OR p.through_id >= a.row_id) \"",
      "// string.CompareOrdinal(row, entry.Through) in a comment is not code",
      "+ \"SET stamped_through_id = p.through_id \"",
    ];

    var sqlFlagged = OneImplementationScan.SqlFindings(functions.Where(f => f.Key != SQL_RULE), ThroughCompared())
      .Select(f => f.Where).Distinct().Order(StringComparer.Ordinal).ToList();
    var csharpFlagged = OneImplementationScan.CSharpFindings("Probe.cs", csharp, CSharpThroughCompared()).Select(f => f.Text).ToList();

    await Assert.That(sqlFlagged).IsEquivalentTo(["wh_reached", "wh_unfinished"])
      .Because("a record compared with through_id either way round is flagged; a call of the one implementation, an "
        + "assignment, a JSON read and a comment are not");
    await Assert.That(csharpFlagged).IsEquivalentTo([csharp[0], csharp[1], csharp[2]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("an ordinal comparison, an operator and SQL text comparing through_id are flagged; a comment and an assignment are not");
  }
}
