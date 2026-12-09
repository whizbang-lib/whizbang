// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Linq.Expressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// Unit tests (no database) for a collective <c>Contains</c> over a list holding a null (#2998): the null is never bound
/// into <c>IN</c>, where it matches nothing, but written as <c>OR &lt;read&gt; IS NULL</c> beside it, for a member that
/// reads a NULL as null; a member with a declared default never does (#2953). Under <c>!</c> the membership is made false
/// before it is negated, since <c>NOT (NULL)</c> drops a row the replay keeps. <c>CollectiveContainsNullTests</c> and
/// <c>DapperCollectiveContainsNullTests</c> run the same shapes against a database and the replay.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
public class CollectivePredicateContainsNullTests {
  private const string TABLE = "wh_per_contains_null_sql";

  static CollectivePredicateContainsNullTests() {
    // What the perspective runner's [ModuleInitializer] registers. The model is this class's own.
    PerspectiveMemberDefaultRegistry.Register(typeof(NullModel), nameof(NullModel.Status), "Draft");
    PerspectivePhysicalFieldRegistry.Register(typeof(NullModel), nameof(NullModel.Score), "score", FieldStorageMode.Split);
  }

  [SuppressIndexAdvisory("test fixture; compiled to SQL text, never queried")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  private sealed class NullModel {
    public string? Note { get; init; }
    public string Status { get; init; } = "Draft";
    public char? Letter { get; init; }
    public int? Score { get; init; }
  }

  private static CollectivePredicateSqlCompiler<NullModel>.CompiledWhereClause _compile(
      Expression<Func<PerspectiveRow<NullModel>, bool>> filter) =>
    CollectivePredicateSqlCompiler<NullModel>.Compile(filter, outerTableName: TABLE);

  [Test]
  public async Task ANullBesideAValue_IsANullTestBesideTheListAsync() {
    var wanted = new List<string?> { null, "a" };

    var result = _compile(r => wanted.Contains(r.Data.Note));

    await Assert.That(result.SqlFragment).IsEqualTo("(data->>'Note' IN (@where_note_0) OR data->>'Note' IS NULL)")
      .Because("IN never matches a NULL, so the null is tested for beside the list, which an index answers");
    await Assert.That(result.Parameters.Count).IsEqualTo(1);
    await Assert.That(result.Parameters["where_note_0"]).IsEqualTo("a");
  }

  [Test]
  public async Task OnlyANull_IsTheNullTestAloneAsync() {
    var wanted = new List<string?> { null };

    var result = _compile(r => wanted.Contains(r.Data.Note));

    await Assert.That(result.SqlFragment).IsEqualTo("data->>'Note' IS NULL");
    await Assert.That(result.Parameters).IsEmpty();
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negation is the shape under test.")]
  public async Task UnderNot_TheMembershipIsMadeFalseBeforeItIsNegatedAsync() {
    var wanted = new List<string?> { null, "a" };

    var result = _compile(r => !wanted.Contains(r.Data.Note));

    await Assert.That(result.SqlFragment)
      .IsEqualTo("NOT (COALESCE((data->>'Note' IN (@where_note_0) OR data->>'Note' IS NULL), FALSE))");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negation is the shape under test.")]
  public async Task UnderNot_WithoutANull_ANullMemberIsStillSelectedAsync() {
    var wanted = new List<string?> { "a" };

    var result = _compile(r => !wanted.Contains(r.Data.Note));

    await Assert.That(result.SqlFragment).IsEqualTo("NOT (COALESCE(data->>'Note' IN (@where_note_0), FALSE))")
      .Because("C#'s !wanted.Contains(null) is true; SQL's NOT (NULL IN ('a')) is NULL and drops the row");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negation is the shape under test.")]
  public async Task UnderNot_AnEmptyList_SelectsEveryRowAsync() {
    var none = new List<string?>();

    var result = _compile(r => !none.Contains(r.Data.Note));

    await Assert.That(result.SqlFragment).IsEqualTo("NOT (COALESCE(data->>'Note' IN (NULL), FALSE))")
      .Because("IN (NULL) is NULL for every row, and NOT (NULL) would select none where the replay selects all");
  }

  [Test]
  public async Task ADefaultedMember_IgnoresTheNull_AndAddsItsAbsentKeysForTheDefaultAsync() {
    var wanted = new List<string?> { null, "Draft" };

    var result = _compile(r => wanted.Contains(r.Data.Status));

    await Assert.That(result.SqlFragment).IsEqualTo("(data->>'Status' IN (@where_status_0) OR data->>'Status' IS NULL)")
      .Because("an absent key reads as Draft, which is listed; the member is never null, so the null matches nothing");
    await Assert.That(result.Parameters.Count).IsEqualTo(1);
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negation is the shape under test.")]
  public async Task ADefaultedMemberUnderNot_OnlyANull_SelectsEveryRowAsync() {
    var wanted = new List<string?> { null };

    var result = _compile(r => !wanted.Contains(r.Data.Status));

    await Assert.That(result.SqlFragment)
      .IsEqualTo("NOT (COALESCE(COALESCE(data->>'Status', @where_status_else) IN (NULL), FALSE))");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negation is the shape under test.")]
  public async Task ADefaultedMemberUnderNot_WithAValue_KeepsTheCoalescedReadAsync() {
    var wanted = new List<string?> { null, "Draft" };

    var result = _compile(r => !wanted.Contains(r.Data.Status));

    await Assert.That(result.SqlFragment)
      .IsEqualTo("NOT (COALESCE(data->>'Status', @where_status_else) IN (@where_status_0))")
      .Because("the coalesced read is never null and nor is any listed value, so the membership is never NULL");
  }

  [Test]
  public async Task ACharMember_CastsTheListAndTestsTheCastForNullAsync() {
    var wanted = new List<char?> { null, 'z' };

    var result = _compile(r => wanted.Contains(r.Data.Letter));

    await Assert.That(result.SqlFragment).IsEqualTo(
      "(((data ->> 'Letter')::character(1)) IN (@where_letter_0::character(1)) OR ((data ->> 'Letter')::character(1)) IS NULL)");
    await Assert.That(result.Parameters["where_letter_0"]).IsEqualTo("z");
  }

  [Test]
  public async Task APhysicalColumn_TestsTheColumnForNullAsync() {
    var wanted = new List<int?> { null, 0 };

    var result = _compile(r => wanted.Contains(r.Data.Score));

    await Assert.That(result.SqlFragment).IsEqualTo("(\"score\" IN (@where_score_0) OR \"score\" IS NULL)");
    await Assert.That(result.Parameters["where_score_0"]).IsEqualTo(0);
  }
}
