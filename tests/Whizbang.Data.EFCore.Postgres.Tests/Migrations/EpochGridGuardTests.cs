// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3157: the digest epoch grid (the epoch a position falls in, and an epoch's first position) is computed once in each
/// language: <c>wh_epoch_of</c> and <c>wh_epoch_start</c> in SQL, <c>IntegrityEpochGrid.EpochOf</c> and <c>EpochStart</c>
/// in C#. It was written inline at 85 sites in 37 SQL functions and again in C#. This reads every function's latest
/// definition and the C# of the integrity paths, and fails on a position or an epoch divided, multiplied or taken modulo
/// by an epoch width anywhere else.
/// </summary>
/// <remarks>
/// The two implementations are held to each other by
/// <c>EpochGridAgreementTests.TheGrid_InSqlAndInCSharp_AgreesOverGeneratedPositionsAndWidthsAsync</c>, and their
/// inlining by <c>EpochGridAgreementTests.TheGridFunctions_AreInlined_NeverCalledByTheEpochPathsAsync</c>.
/// </remarks>
/// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1442_TheEpochGridIsComputedOnce.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityEpochGrid.cs</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class EpochGridGuardTests {
  private const string EPOCH_OF = "wh_epoch_of";
  private const string EPOCH_START = "wh_epoch_start";
  private const string CSHARP_GRID = "IntegrityEpochGrid.cs";

  // An epoch width: a width variable, parameter or column, or the lane's width read through _wh_epoch_width.
  private const string WIDTH = @"(?:(?:__SCHEMA__\.)?_wh_epoch_width\s*\(|[\w.]*width\b)";

  // The grid written inline: a width on either side of a division, a product or a remainder.
  [GeneratedRegex(@"[/*%]\s*" + WIDTH + @"|[\w.]*width\b\s*[/*%]", RegexOptions.IgnoreCase)]
  private static partial Regex GridInline();

  // C#: an epoch width on either side of a division, a product or a remainder, in code or in SQL a driver builds.
  [GeneratedRegex(@"[/*%]\s*[\w.]*(?:EpochWidth|epoch_width|\bWidth)\b|\b(?:EpochWidth|epoch_width)\b\s*[/*%]")]
  private static partial Regex CSharpGridInline();

  [Test]
  public async Task NoSqlFunction_ComputesTheEpochGridInline_OutsideTheOneImplementationAsync() {
    var functions = OneImplementationScan.LatestDefinitions();
    await Assert.That(functions.Keys).Contains(EPOCH_OF).Because("precondition: the epoch of a position is defined");
    await Assert.That(functions.Keys).Contains(EPOCH_START).Because("precondition: an epoch's start is defined");
    await Assert.That(functions.Keys).Contains("compute_type_digests_epoch_window").Because("precondition: the window read is among the functions read");

    var findings = OneImplementationScan.SqlFindings(functions.Where(f => f.Key is not EPOCH_OF and not EPOCH_START), GridInline());
    var offenders = findings.ConvertAll(f => $"{f.Where}: {f.Text}");

    await Assert.That(offenders).IsEmpty()
      .Because($"these compute the epoch grid inline; call {EPOCH_OF} and {EPOCH_START}: " + string.Join(" | ", offenders));
  }

  [Test]
  public async Task NoCSharpPath_ComputesTheEpochGrid_OutsideTheOneImplementationAsync() {
    var files = OneImplementationScan.CSharpFiles(
      "src/Whizbang.Core/Messaging", "src/Whizbang.Core/Workers", "src/Whizbang.Data.Postgres",
      "src/Whizbang.Data.EFCore.Postgres", "src/Whizbang.Data.Dapper.Postgres");
    await Assert.That(files.Select(Path.GetFileName)).Contains(CSHARP_GRID)
      .Because("precondition: the scan reads the grid, or it is not reading what it guards");

    var offenders = new List<string>();
    foreach (var file in files.Where(f => Path.GetFileName(f) != CSHARP_GRID)) {
      offenders.AddRange(OneImplementationScan.CSharpFindings(Path.GetFileName(file), await File.ReadAllLinesAsync(file), CSharpGridInline())
        .Select(f => $"{f.Where}: {f.Text}"));
    }

    await Assert.That(offenders).IsEmpty()
      .Because($"these compute the epoch grid outside {CSHARP_GRID}: " + string.Join(" | ", offenders));
  }

  [Test]
  public async Task TheGuard_FlagsEachWayOfWritingTheGridInline_AndPassesTheOneImplementationAsync() {
    var functions = OneImplementationScan.LatestDefinitions([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_divides(p_position BIGINT, p_width BIGINT) RETURNS BIGINT AS $$
          -- p_position / p_width in a comment is not code
          SELECT p_position / p_width
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_multiplies(p_epoch BIGINT) RETURNS BIGINT AS $$
          SELECT (p_epoch + 1) * f.epoch_width FROM __SCHEMA__.wh_digest_epoch_frontiers f
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_takes_the_remainder(p_since BIGINT, v_width BIGINT) RETURNS BOOLEAN AS $$
          SELECT p_since % v_width = 0
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reads_the_lane(p_lane UUID, p_position BIGINT) RETURNS BIGINT AS $$
          SELECT p_position / __SCHEMA__._wh_epoch_width(p_lane)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_width_first(v_width BIGINT, p_epoch BIGINT) RETURNS BIGINT AS $$
          SELECT v_width * p_epoch
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_asks(p_position BIGINT, v_width BIGINT) RETURNS BOOLEAN AS $$
          SELECT __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(p_position, v_width) + 1, v_width) > p_position + v_width
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_epoch_of(p_position BIGINT, p_width BIGINT) RETURNS BIGINT AS $$
          SELECT p_position / p_width
        $$ LANGUAGE sql IMMUTABLE;
        """),
    ]);
    string[] csharp = [
      "SinceSequence = group.Epoch * group.EpochWidth,",
      "var start = since - (since % Width);",
      "cmd.CommandText = \"SELECT (f.closed_through_epoch + 1) * f.epoch_width \" +",
      "var epoch = position / grid.Width;",
      "// group.Epoch * group.EpochWidth in a comment is not code",
      "UntilSequence = IntegrityEpochGrid.EpochStart(group.Epoch + 2, group.EpochWidth),",
      "message.Shortened ? 2 * width : null",
    ];

    var sqlFlagged = OneImplementationScan.SqlFindings(functions.Where(f => f.Key is not EPOCH_OF and not EPOCH_START), GridInline())
      .Select(f => f.Where).Distinct().Order(StringComparer.Ordinal).ToList();
    var csharpFlagged = OneImplementationScan.CSharpFindings("Probe.cs", csharp, CSharpGridInline()).Select(f => f.Text).ToList();

    await Assert.That(sqlFlagged).IsEquivalentTo(["wh_divides", "wh_multiplies", "wh_reads_the_lane", "wh_takes_the_remainder", "wh_width_first"])
      .Because("a division, a product and a remainder by a width, either way round and through the lane's width, are "
        + "flagged; calls of the one implementation, a sum with a width and a comment are not");
    await Assert.That(csharpFlagged).IsEquivalentTo([csharp[0], csharp[1], csharp[2], csharp[3]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a product, a remainder and a division by an epoch width, in code or SQL text, are flagged; the grid's own "
        + "methods, a comment and a window width doubled are not");
  }
}
