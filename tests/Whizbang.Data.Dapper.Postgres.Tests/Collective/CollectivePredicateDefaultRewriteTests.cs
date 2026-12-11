// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Linq.Expressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Postgres.Collective;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// Unit tests (no database) for how the collective WHERE compiler writes a comparison of a member that reads an absent
/// key as a known value, a declared default or an explicit <c>??</c> (#2953): the member's own read, the expression its
/// index is built over, with <c>OR member IS NULL</c> only when the known value satisfies the comparison, and the
/// coalesced form kept under a NOT and in a correlation where it cannot be decided. <c>CollectiveDefaultedIndexUsageTests</c>
/// runs the same shapes against a database and its indexes.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
public class CollectivePredicateDefaultRewriteTests {
  private const string TABLE = "wh_per_default_rewrite";
  private const string ORDINAL = "((data ->> 'Ordinal')::bigint)";
  private const string RATIO = "((data ->> 'Ratio')::real)";

  static CollectivePredicateDefaultRewriteTests() {
    PerspectiveMemberDefaultRegistry.Register(typeof(RewriteModel), nameof(RewriteModel.Status), "Draft");
    PerspectiveMemberDefaultRegistry.Register(typeof(RewriteModel), nameof(RewriteModel.Ordinal), 5L);
    PerspectiveMemberDefaultRegistry.Register(typeof(RewriteModel), nameof(RewriteModel.Ratio), 0.5f);
    PerspectiveMemberDefaultRegistry.Register(typeof(RewriteModel), nameof(RewriteModel.Weight), 0.5d);
    PerspectiveMemberDefaultRegistry.Register(typeof(RewriteModel), nameof(RewriteModel.Money), 1.5m);
    PerspectiveMemberDefaultRegistry.Register(typeof(RewriteModel), nameof(RewriteModel.Active), true);
    PerspectiveMemberDefaultRegistry.Register(typeof(RewriteSibling), nameof(RewriteSibling.Ordinal), 5L);
  }

  [SuppressIndexAdvisory("test fixture; compiled to SQL text, never queried")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  private sealed class RewriteModel {
    public string Status { get; init; } = "Draft";
    public string Label { get; init; } = "";
    public long Ordinal { get; init; } = 5;
    public long Big { get; init; }
    public long? MaybeBig { get; init; }
    public float Ratio { get; init; } = 0.5f;
    public double Weight { get; init; } = 0.5d;
    public decimal Money { get; init; } = 1.5m;
    public bool Active { get; init; } = true;
  }

  [SuppressIndexAdvisory("test fixture; compiled to SQL text, never queried")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Read by the expression tree under test.")]
  private sealed class RewriteSibling {
    public long Ordinal { get; init; } = 5;
    public long Big { get; init; }
  }

  private static CollectivePredicateSqlCompiler<RewriteModel>.CompiledWhereClause _compile(
      Expression<Func<PerspectiveRow<RewriteModel>, bool>> filter) =>
    CollectivePredicateSqlCompiler<RewriteModel>.Compile(filter, outerTableName: TABLE);

  private static readonly DapperCollectiveQuery _q = new(new Dictionary<Type, string> { [typeof(RewriteSibling)] = "wh_per_sibling" });

  // ── Against a value ───────────────────────────────────────────────────

  [Test]
  public async Task Inequality_WithTheDefault_LeavesTheAbsentKeysOutAsync() {
    var result = _compile(r => r.Data.Status != "Draft");

    await Assert.That(result.SqlFragment).IsEqualTo("data->>'Status' <> @where_status")
      .Because("an absent key reads as Draft, which the inequality excludes");
  }

  [Test]
  public async Task InequalityWithNull_OnADefaultedMember_HoldsForEveryRowAsync() {
    var result = _compile(r => r.Data.Status != null);

    await Assert.That(result.SqlFragment).IsEqualTo("TRUE");
  }

  [Test]
  public async Task Equality_UnderANot_KeepsTheCoalescedReadAsync() {
#pragma warning disable RCS1068, S1940 // the negation is the shape under test
    var result = _compile(r => !(r.Data.Status == "Approved"));
#pragma warning restore RCS1068, S1940

    await Assert.That(result.SqlFragment).IsEqualTo("NOT (COALESCE(data->>'Status', @where_status_else) = @where_status)")
      .Because("no index answers a negation, and the coalesced read is never null, so NOT never meets a NULL");
  }

  [Test]
  public async Task Equality_WithTheDefault_AddsTheAbsentKeysAsync() {
    var result = _compile(r => r.Data.Status == "Draft");

    await Assert.That(result.SqlFragment).IsEqualTo("(data->>'Status' = @where_status OR data->>'Status' IS NULL)");
    await Assert.That(result.Parameters.Keys).IsEquivalentTo(["where_status"])
      .Because("the default is decided when the SQL is built, so it is never bound");
  }

  [Test]
  public async Task EqualityWithNull_OnADefaultedMember_HoldsForNoRowAsync() {
    var result = _compile(r => r.Data.Status == null);

    await Assert.That(result.SqlFragment).IsEqualTo("FALSE");
  }

  [Test]
  public async Task NullTest_UnderANot_KeepsTheCoalescedReadAsync() {
#pragma warning disable RCS1068, S1940 // the negation is the shape under test
    var result = _compile(r => !(r.Data.Status == null));
#pragma warning restore RCS1068, S1940

    await Assert.That(result.SqlFragment).IsEqualTo("NOT (COALESCE(data->>'Status', @where_status_else) IS NULL)");
  }

  [Test]
  public async Task Equality_OnAFloatMemberAgainstADouble_ComparesTheDefaultAsADoubleAsync() {
    var result = _compile(r => r.Data.Ratio == 0.5d);

    await Assert.That(result.SqlFragment).IsEqualTo($"({RATIO} = @where_ratio OR {RATIO} IS NULL)")
      .Because("PostgreSQL compares a real with a double precision as a double, and 0.5f is exactly 0.5");
  }

  [Test]
  [Arguments(true, true)]
  [Arguments(false, false)]
  public async Task Equality_OnABoolMember_AddsTheAbsentKeysWhenTheDefaultMatchesAsync(bool wanted, bool added) {
    var result = _compile(r => r.Data.Active == wanted);

    const string active = "((data ->> 'Active')::boolean)";
    var compared = $"{active} = @where_active";
    await Assert.That(result.SqlFragment).IsEqualTo(added ? $"({compared} OR {active} IS NULL)" : compared);
  }

  [Test]
  public async Task Contains_WithTheDefault_AddsTheAbsentKeysAsync() {
    var wanted = new List<string> { "Approved", "Draft" };

    var result = _compile(r => wanted.Contains(r.Data.Status));

    await Assert.That(result.SqlFragment)
      .IsEqualTo("(data->>'Status' IN (@where_status_0, @where_status_1) OR data->>'Status' IS NULL)");
  }

  [Test]
  public async Task Contains_WithANull_LeavesTheAbsentKeysOutAsync() {
    var wanted = new List<string?> { null };

    var result = _compile(r => wanted.Contains(r.Data.Status));

    await Assert.That(result.SqlFragment).IsEqualTo("data->>'Status' IN (NULL)")
      .Because("an absent key reads as Draft, which is not null, so a listed null matches no row; it is never bound (#2998)");
  }

  [Test]
  public async Task Contains_UnderANot_KeepsTheCoalescedReadAsync() {
    var wanted = new List<string> { "Draft" };

#pragma warning disable RCS1068, S1940 // the negation is the shape under test
    var result = _compile(r => !wanted.Contains(r.Data.Status));
#pragma warning restore RCS1068, S1940

    await Assert.That(result.SqlFragment)
      .IsEqualTo("NOT (COALESCE(data->>'Status', @where_status_else) IN (@where_status_0))");
  }

  [Test]
  public async Task Contains_WithoutTheDefault_LeavesTheAbsentKeysOutAsync() {
    var wanted = new List<string> { "Approved" };

    var result = _compile(r => wanted.Contains(r.Data.Status));

    await Assert.That(result.SqlFragment).IsEqualTo("data->>'Status' IN (@where_status_0)");
  }

  [Test]
  public async Task Contains_OnAMemberWithNoDefault_IsTheBareListAsync() {
    var wanted = new List<string> { "a" };

    var result = _compile(r => wanted.Contains(r.Data.Label));

    await Assert.That(result.SqlFragment).IsEqualTo("data->>'Label' IN (@where_label_0)");
  }

  [Test]
  [Arguments("<", 6L, true)]
  [Arguments("<", 5L, false)]
  [Arguments("<=", 5L, true)]
  [Arguments("<=", 4L, false)]
  [Arguments(">", 4L, true)]
  [Arguments(">", 5L, false)]
  [Arguments(">=", 5L, true)]
  [Arguments(">=", 6L, false)]
  public async Task Ordering_AddsTheAbsentKeysExactlyWhenTheDefaultSatisfiesItAsync(string op, long value, bool added) {
    Expression<Func<PerspectiveRow<RewriteModel>, bool>> filter = op switch {
      "<" => r => r.Data.Ordinal < value,
      "<=" => r => r.Data.Ordinal <= value,
      ">" => r => r.Data.Ordinal > value,
      _ => r => r.Data.Ordinal >= value,
    };

    var result = _compile(filter);

    var compared = $"{ORDINAL} {op} @where_ordinal";
    await Assert.That(result.SqlFragment).IsEqualTo(added ? $"({compared} OR {ORDINAL} IS NULL)" : compared)
      .Because($"5 {op} {value} decides whether an absent key, read as 5, is in");
  }

  [Test]
  public async Task Ordering_WithTheValueOnTheLeft_DecidesFromTheValueSideAsync() {
    var satisfied = _compile(r => 6L > r.Data.Ordinal);
    var notSatisfied = _compile(r => 5L > r.Data.Ordinal);

    await Assert.That(satisfied.SqlFragment).IsEqualTo($"(@where_ordinal > {ORDINAL} OR {ORDINAL} IS NULL)");
    await Assert.That(notSatisfied.SqlFragment).IsEqualTo($"@where_ordinal > {ORDINAL}");
  }

  [Test]
  public async Task Ordering_UnderANot_KeepsTheCoalescedReadAsync() {
#pragma warning disable RCS1068, S1940 // the negation is the shape under test
    var result = _compile(r => !(r.Data.Ordinal < 6L));
#pragma warning restore RCS1068, S1940

    await Assert.That(result.SqlFragment)
      .IsEqualTo($"NOT (COALESCE(COALESCE({ORDINAL}, @where_ordinal_else) < @where_ordinal, FALSE))");
  }

  [Test]
  public async Task Ordering_AgainstANull_AddsNoAbsentKeysAsync() {
    long? none = null;

    var result = _compile(r => r.Data.Ordinal < none);

    await Assert.That(result.SqlFragment).IsEqualTo($"{ORDINAL} < @where_ordinal")
      .Because("nothing is less than a null in SQL, the default included");
  }

  [Test]
  public async Task Ordering_AFloatMemberAgainstADouble_ComparesTheDefaultAsADoubleAsync() {
    var bound = 0.75d;

    var result = _compile(r => r.Data.Ratio < bound);

    await Assert.That(result.SqlFragment).IsEqualTo($"({RATIO} < @where_ratio OR {RATIO} IS NULL)");
  }

  [Test]
  public async Task Ordering_ALongMemberAgainstADecimal_ComparesTheDefaultAsADecimalAsync() {
    var bound = 5.5m;

    var result = _compile(r => r.Data.Ordinal < bound);

    await Assert.That(result.SqlFragment).IsEqualTo($"({ORDINAL} < @where_ordinal OR {ORDINAL} IS NULL)");
  }

  [Test]
  [Arguments("double member, double value", false)]
  [Arguments("long member, double value", true)]
  [Arguments("long member, float value", true)]
  [Arguments("decimal member, decimal value", false)]
  public async Task Ordering_ComparesTheDefaultOnTheWiderOfTheTwoNumberTypesAsync(string shape, bool added) {
    var (filter, read) = shape switch {
      "double member, double value" => ((Expression<Func<PerspectiveRow<RewriteModel>, bool>>)(r => r.Data.Weight < 0.25d),
        "((data ->> 'Weight')::double precision)"),
      "long member, double value" => (r => r.Data.Ordinal < 5.5d, ORDINAL),
      "long member, float value" => (r => r.Data.Ordinal < 5.5f, ORDINAL),
      _ => (r => r.Data.Money < 1m, "((data ->> 'Money')::numeric)"),
    };

    var result = _compile(filter);

    var compared = $"{read} < @{result.Parameters.Keys.Single()}";
    await Assert.That(result.SqlFragment).IsEqualTo(added ? $"({compared} OR {read} IS NULL)" : compared)
      .Because(shape);
  }

  [Test]
  public async Task Ordering_AgainstANullOnTheLeft_AddsNoAbsentKeysAsync() {
    long? none = null;

    var result = _compile(r => none > r.Data.Ordinal);

    await Assert.That(result.SqlFragment).IsEqualTo($"@where_ordinal > {ORDINAL}");
  }

  [Test]
  public async Task AnExplicitCoalesce_OverADefaultedMember_IsNeverTakenAsync() {
    var result = _compile(r => ((long?)r.Data.Ordinal ?? 100L) > 4L);

    await Assert.That(result.SqlFragment).IsEqualTo($"({ORDINAL} > @where_ordinal OR {ORDINAL} IS NULL)")
      .Because("the member reads an absent key as its default, 5, so it is never null and the ?? is dead");
  }

  // ── Correlations ──────────────────────────────────────────────────────

  [Test]
  public async Task Correlation_WithADefaultedLeftSide_ExpandsItAsync() {
    var result = _compile(r => r.Data.Ordinal == r.Data.Big);

    await Assert.That(result.SqlFragment).IsEqualTo(
      $"({ORDINAL} = ((data ->> 'Big')::bigint) OR ({ORDINAL} IS NULL AND @where_ordinal_else = ((data ->> 'Big')::bigint)))");
  }

  [Test]
  public async Task Correlation_WithADefaultedRightSide_ExpandsItAsync() {
    var result = _compile(r => r.Data.Big < r.Data.Ordinal);

    await Assert.That(result.SqlFragment).IsEqualTo(
      $"(((data ->> 'Big')::bigint) < {ORDINAL} OR ({ORDINAL} IS NULL AND ((data ->> 'Big')::bigint) < @where_ordinal_else))");
  }

  [Test]
  public async Task Correlation_WithBothSidesDefaulted_ExpandsTheLeftAndCoalescesTheRightAsync() {
    var result = _compile(r => _q.Of<RewriteSibling>().Any(s => s.Data.Ordinal == r.Data.Ordinal));

    await Assert.That(result.SqlFragment).IsEqualTo(
      "EXISTS (SELECT 1 FROM wh_per_sibling s WHERE (((s.data ->> 'Ordinal')::bigint) = "
      + "COALESCE(((wh_per_default_rewrite.data ->> 'Ordinal')::bigint), @where_ordinal_else_1) OR "
      + "(((s.data ->> 'Ordinal')::bigint) IS NULL AND @where_ordinal_else = "
      + "COALESCE(((wh_per_default_rewrite.data ->> 'Ordinal')::bigint), @where_ordinal_else_1))))");
  }

  [Test]
  public async Task Correlation_UnderANot_KeepsTheCoalescedReadsAsync() {
#pragma warning disable RCS1068, S1940 // the negation is the shape under test
    var result = _compile(r => !(r.Data.Ordinal == r.Data.Big));
#pragma warning restore RCS1068, S1940

    await Assert.That(result.SqlFragment)
      .IsEqualTo($"NOT (COALESCE({ORDINAL}, @where_ordinal_else) IS NOT DISTINCT FROM ((data ->> 'Big')::bigint))")
      .Because("Big declares no default here, so it can read as null, and the equality must be two-valued before the "
        + "NOT: C#'s !(5 == null) is true (#3000)");
  }

  [Test]
  public async Task Correlation_WithNoDefault_ComparesTheReadsAsync() {
    var result = _compile(r => r.Data.Big == r.Data.MaybeBig);

    await Assert.That(result.SqlFragment).IsEqualTo(
      "(((data ->> 'Big')::bigint) = ((data ->> 'MaybeBig')::bigint) OR "
      + "(((data ->> 'Big')::bigint) IS NULL AND ((data ->> 'MaybeBig')::bigint) IS NULL))")
      .Because("both sides can read as null, and C# holds null == null true (#3000); a = b stays for an index");
  }

  [Test]
  public async Task OrderedCorrelation_WithADefaultedSide_ExpandsItAsync() {
    var result = _compile(r => r.Data.Ordinal > r.Data.Big);

    await Assert.That(result.SqlFragment).IsEqualTo(
      $"({ORDINAL} > ((data ->> 'Big')::bigint) OR ({ORDINAL} IS NULL AND @where_ordinal_else > ((data ->> 'Big')::bigint)))");
  }

  [Test]
  public async Task OrderedCorrelation_UnderANot_KeepsTheCoalescedReadsAsync() {
#pragma warning disable RCS1068, S1940 // the negation is the shape under test
    var result = _compile(r => !(r.Data.Big > r.Data.Ordinal));
#pragma warning restore RCS1068, S1940

    await Assert.That(result.SqlFragment).IsEqualTo(
      $"NOT (COALESCE(((data ->> 'Big')::bigint) > COALESCE({ORDINAL}, @where_ordinal_else), FALSE))");
  }
}
