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
/// Unit tests (no database) for how the collective WHERE compiler reads a document member: through the cast an
/// <c>[Indexed]</c> member's index is built over, chosen by the member's type, for an equality and an ordering alike, and
/// with the value bound as the scalar the document stores (#2823). <c>CollectiveJsonIndexUsageTests</c> plans the same
/// filters against the indexes; these pin the choice for every type, including those no index can be built for.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
public class CollectivePredicateStoreTypeTests {
  private const string TABLE = "wh_per_store_type";

  static CollectivePredicateStoreTypeTests() {
    // What the perspective runner's [ModuleInitializer] registers for a member whose declaration carries an initializer.
    PerspectiveMemberDefaultRegistry.Register(typeof(TypedModel), nameof(TypedModel.Grade), 'D');
  }

  [SuppressIndexAdvisory("test fixture; compiled to SQL text, never queried")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  private sealed class TypedModel {
    public string Text { get; init; } = "";
    public bool Flag { get; init; }
    public byte Tiny { get; init; }
    public sbyte SignedTiny { get; init; }
    public short Small { get; init; }
    public ushort Unsigned16 { get; init; }
    public int Count { get; init; }
    public uint Unsigned32 { get; init; }
    public long Big { get; init; }
    public ulong Huge { get; init; }
    public decimal Money { get; init; }
    public float Ratio { get; init; }
    public double Score { get; init; }
    public Guid Reference { get; init; }
    public DateTimeOffset Stamp { get; init; }
    public DateTime At { get; init; }
    public DateOnly Day { get; init; }
    public TimeOnly Clock { get; init; }
    public TimeSpan Span { get; init; }
    public Grade Level { get; init; }
    public Grade? MaybeLevel { get; init; }
    public WideGrade WideLevel { get; init; }
    public int? Optional { get; init; }
    public char Letter { get; init; }
    public char? MaybeLetter { get; init; }
    public char Grade { get; init; } = 'D';
  }

  private enum Grade : long { Low, High }

  private enum WideGrade : ulong { Low, High }

  private static CollectivePredicateSqlCompiler<TypedModel>.CompiledWhereClause _compile(
      Expression<Func<PerspectiveRow<TypedModel>, bool>> filter) =>
    CollectivePredicateSqlCompiler<TypedModel>.Compile(filter, outerTableName: TABLE);

  private static readonly Guid _reference = Guid.Parse("01938a4e-0000-7000-8000-000000002823");

  /// <summary>Each member's equality, its SQL and the value it binds.</summary>
  private static (Expression<Func<PerspectiveRow<TypedModel>, bool>> Filter, string Sql, object Bound) _equality(string type) {
    var reference = _reference;
    var stamp = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    return type switch {
      "string" => (r => r.Data.Text == "x", "data->>'Text' = @where_text", "x"),
      "byte" => (r => r.Data.Tiny == 7, "((data ->> 'Tiny')::smallint) = @where_tiny", 7L),
      "sbyte" => (r => r.Data.SignedTiny == -7, "((data ->> 'SignedTiny')::smallint) = @where_signedtiny", -7L),
      "short" => (r => r.Data.Small == 7, "((data ->> 'Small')::smallint) = @where_small", 7L),
      "ushort" => (r => r.Data.Unsigned16 == 7, "((data ->> 'Unsigned16')::integer) = @where_unsigned16", 7L),
      "int" => (r => r.Data.Count == 7, "((data ->> 'Count')::integer) = @where_count", 7L),
      "uint" => (r => r.Data.Unsigned32 == 7, "((data ->> 'Unsigned32')::bigint) = @where_unsigned32", 7L),
      "long" => (r => r.Data.Big == 7, "((data ->> 'Big')::bigint) = @where_big", 7L),
      "ulong" => (r => r.Data.Huge == 7, "data->>'Huge' = @where_huge", "7"),
      "decimal" => (r => r.Data.Money == 1.50m, "((data ->> 'Money')::numeric) = @where_money", 1.50m),
      "float" => (r => r.Data.Ratio == 1.5f, "((data ->> 'Ratio')::real) = @where_ratio", 1.5f),
      "double" => (r => r.Data.Score == 1.5d, "((data ->> 'Score')::double precision) = @where_score", 1.5d),
      "guid" => (r => r.Data.Reference == reference, "((data ->> 'Reference')::uuid) = @where_reference", reference),
      "datetimeoffset" => (r => r.Data.Stamp == stamp, "((data ->> 'Stamp')::bigint) = @where_stamp",
        CanonicalTemporalFormat.ToEpochMicroseconds(stamp)),
      "enum" => (r => r.Data.Level == Grade.High, "((data ->> 'Level')::bigint) = @where_level", 1L),
      _ => (r => r.Data.MaybeLevel == Grade.High, "((data ->> 'MaybeLevel')::bigint) = @where_maybelevel", 1L),
    };
  }

  [Test]
  [Arguments("string")]
  [Arguments("byte")]
  [Arguments("sbyte")]
  [Arguments("short")]
  [Arguments("ushort")]
  [Arguments("int")]
  [Arguments("uint")]
  [Arguments("long")]
  [Arguments("ulong")]
  [Arguments("decimal")]
  [Arguments("float")]
  [Arguments("double")]
  [Arguments("guid")]
  [Arguments("datetimeoffset")]
  [Arguments("enum")]
  [Arguments("nullable enum")]
  public async Task Equality_ReadsTheMemberThroughItsStoreTypeAndBindsTheStoredScalarAsync(string type) {
    var (filter, sql, bound) = _equality(type);

    var result = _compile(filter);

    await Assert.That(result.SqlFragment).IsEqualTo(sql);
    await Assert.That(result.Parameters.Single().Value).IsEqualTo(bound);
  }

  [Test]
  public async Task Equality_OnABool_ReadsItAsABooleanAndBindsTheBoolAsync() {
#pragma warning disable S1125, RCS1033 // The comparison with true is the shape under test: an equality on a bool member.
    var result = _compile(r => r.Data.Flag == true);
#pragma warning restore S1125, RCS1033

    await Assert.That(result.SqlFragment).IsEqualTo("((data ->> 'Flag')::boolean) = @where_flag");
    await Assert.That(result.Parameters["where_flag"] is true).IsTrue()
      .Because("a bool is stored as JSON true, so the text 'True' would never match it");
  }

  [Test]
  public async Task Equality_OnATemporal_BindsTheStoredMicrosecondCountForEachKindAsync() {
    var at = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    var day = new DateOnly(2030, 1, 1);
    var clock = new TimeOnly(12, 30);
    var span = TimeSpan.FromMinutes(90);

    await Assert.That(_compile(r => r.Data.At == at).Parameters.Single().Value)
      .IsEqualTo(CanonicalTemporalFormat.ToEpochMicroseconds(at));
    await Assert.That(_compile(r => r.Data.Day == day).Parameters.Single().Value)
      .IsEqualTo(CanonicalTemporalFormat.ToEpochMicroseconds(day));
    await Assert.That(_compile(r => r.Data.Clock == clock).Parameters.Single().Value)
      .IsEqualTo(CanonicalTemporalFormat.ToMicrosecondsOfDay(clock));
    await Assert.That(_compile(r => r.Data.Span == span).SqlFragment).IsEqualTo("((data ->> 'Span')::bigint) = @where_span");
  }

  [Test]
  public async Task Ordering_ReadsTheMemberThroughTheSameStoreTypeAsEqualityAsync() {
    await Assert.That(_compile(r => r.Data.Count > 3).SqlFragment).IsEqualTo("((data ->> 'Count')::integer) > @where_count");
    await Assert.That(_compile(r => r.Data.Score > 3).SqlFragment)
      .IsEqualTo("((data ->> 'Score')::double precision) > @where_score");
  }

  [Test]
  public async Task Ordering_OnAMemberNoIndexCanBeBuiltFor_StillReadsItAsANumericAsync() {
    var result = _compile(r => r.Data.Huge > 3);

    await Assert.That(result.SqlFragment).IsEqualTo("(data->>'Huge')::numeric > @where_huge")
      .Because("an unsigned long has no store type an index is built over, and text orders '10' before '9'");
  }

  [Test]
  public async Task Contains_OnAnEnumOverAnUnsignedLong_StaysTextAndBindsTheUnderlyingNumberAsync() {
    var wanted = new List<WideGrade> { WideGrade.High };

    var result = _compile(r => wanted.Contains(r.Data.WideLevel));

    await Assert.That(result.SqlFragment).IsEqualTo("data->>'WideLevel' IN (@where_widelevel_0)")
      .Because("no index is built over an unsigned long, so the member keeps its text read");
    await Assert.That(result.Parameters["where_widelevel_0"]).IsEqualTo("1")
      .Because("an enumeration is stored as its number, not its name");
  }

  [Test]
  public async Task NullTest_OnANullableMember_ReadsItThroughItsStoreTypeAsync() {
    var result = _compile(r => r.Data.Optional == null);

    await Assert.That(result.SqlFragment).IsEqualTo("((data ->> 'Optional')::integer) IS NULL");
  }

  [Test]
  public async Task Contains_BindsEachValueAsTheStoredScalarAsync() {
    var wanted = new[] { _reference };

    var result = _compile(r => wanted.Contains(r.Data.Reference));

    await Assert.That(result.SqlFragment).IsEqualTo("((data ->> 'Reference')::uuid) IN (@where_reference_0)");
    await Assert.That(result.Parameters["where_reference_0"]).IsEqualTo(_reference);
  }

  // ── A char member (#2954, #2986) ──────────────────────────────────────

  [Test]
  public async Task CharEquality_BindsTheCharacterNotItsCodePointAsync() {
    var result = _compile(r => r.Data.Letter == 'x');

    await Assert.That(result.SqlFragment)
      .IsEqualTo("((data ->> 'Letter')::character(1)) = @where_letter::character(1)")
      .Because("a char is read through the character(1) cast its index is built over, the cast Entity Framework "
        + "compares through, and the bound text is cast to match, or PostgreSQL compares the two as text and the "
        + "index goes unused (#2986)");
    await Assert.That(result.Parameters["where_letter"]).IsEqualTo("x")
      .Because("C# compares two chars as their code points, so the predicate carries 120, not 'x'");
  }

  [Test]
  public async Task CharEquality_WithACapturedChar_BindsTheCharacterAsync() {
    var wanted = 'x';

    var result = _compile(r => r.Data.MaybeLetter == wanted);

    await Assert.That(result.Parameters["where_maybeletter"]).IsEqualTo("x");
  }

  [Test]
  public async Task CharEquality_WithACapturedCodePoint_BindsTheCharacterAsync() {
    ushort code = 'x';

    var result = _compile(r => r.Data.Letter == code);

    await Assert.That(result.Parameters["where_letter"]).IsEqualTo("x")
      .Because("the code point arrives as whatever integer the author captured");
  }

  [Test]
  public async Task CharContains_BindsEachCharacterAndTestsANullBesideThemAsync() {
    var wanted = new List<char?> { null, 'y' };

    var result = _compile(r => wanted.Contains(r.Data.MaybeLetter));

    await Assert.That(result.Parameters.Count).IsEqualTo(1)
      .Because("a null in the list is a null test, never a bound value IN can match nothing with (#2998)");
    await Assert.That(result.Parameters["where_maybeletter_0"]).IsEqualTo("y");
  }

  [Test]
  public async Task CharContains_CastsEachBoundCharacterAsync() {
    var wanted = new List<char> { 'x', 'y' };

    var result = _compile(r => wanted.Contains(r.Data.Letter));

    await Assert.That(result.SqlFragment).IsEqualTo(
      "((data ->> 'Letter')::character(1)) IN (@where_letter_0::character(1), @where_letter_1::character(1))");
  }

  [Test]
  public async Task CharNullTest_ReadsTheMemberThroughItsCastAsync() {
    var result = _compile(r => r.Data.MaybeLetter == null);

    await Assert.That(result.SqlFragment).IsEqualTo("((data ->> 'MaybeLetter')::character(1)) IS NULL");
    await Assert.That(result.Parameters).IsEmpty();
  }

  [Test]
  public async Task CharIndexCandidate_IsTheCastTheIndexIsBuiltOverAsync() {
    var result = _compile(r => r.Data.Letter == 'x');

    await Assert.That(result.ReferencedJsonPaths)
      .IsEquivalentTo([new ReferencedJsonPath(TABLE, "((data ->> 'Letter')::character(1))")]);
  }

  [Test]
  public async Task CharCorrelation_ComparesTheTwoCastsAsync() {
    var result = _compile(r => r.Data.Letter == r.Data.MaybeLetter);

    await Assert.That(result.SqlFragment).IsEqualTo(
      "(((data ->> 'Letter')::character(1)) = ((data ->> 'MaybeLetter')::character(1)) OR "
      + "(((data ->> 'Letter')::character(1)) IS NULL AND ((data ->> 'MaybeLetter')::character(1)) IS NULL))")
      .Because("neither side declares a default here, so both can read as null, and C# holds null == null true (#3000)");
  }

  [Test]
  public async Task DefaultedCharEquality_AddsTheAbsentKeysWhenTheDefaultMatchesAsync() {
    var result = _compile(r => r.Data.Grade == 'D');

    await Assert.That(result.SqlFragment).IsEqualTo(
      "(((data ->> 'Grade')::character(1)) = @where_grade::character(1) OR ((data ->> 'Grade')::character(1)) IS NULL)")
      .Because("an absent key reads as the declared default 'D', which the comparison holds for (#2953)");
    await Assert.That(result.Parameters["where_grade"]).IsEqualTo("D");
  }

  [Test]
  public async Task DefaultedCharEquality_IsTheBareComparisonWhenTheDefaultDoesNotMatchAsync() {
    var result = _compile(r => r.Data.Grade == 'O');

    await Assert.That(result.SqlFragment).IsEqualTo("((data ->> 'Grade')::character(1)) = @where_grade::character(1)");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negated equality is the case under test.")]
  public async Task DefaultedCharUnderNot_CoalescesWithTheCastDefaultAsync() {
#pragma warning disable RCS1068 // the negation of an equality is the shape under test
    var result = _compile(r => !(r.Data.Grade == 'D'));
#pragma warning restore RCS1068

    await Assert.That(result.SqlFragment).IsEqualTo(
      "NOT (COALESCE(((data ->> 'Grade')::character(1)), @where_grade_else::character(1)) = @where_grade::character(1))")
      .Because("both sides of COALESCE must be character(1), and the bound text is cast to match");
    await Assert.That(result.Parameters["where_grade_else"]).IsEqualTo("D");
  }

  [Test]
  public async Task DefaultedCharCorrelation_CastsTheDefaultPlaceholderAsync() {
    var result = _compile(r => r.Data.Grade == r.Data.Letter);

    await Assert.That(result.SqlFragment).IsEqualTo(
      "(((data ->> 'Grade')::character(1)) = ((data ->> 'Letter')::character(1)) OR "
      + "(((data ->> 'Grade')::character(1)) IS NULL AND @where_grade_else::character(1) = ((data ->> 'Letter')::character(1))))");
  }

  [Test]
  public async Task CharOrdering_IsRefusedAsync() {
    await Assert.That(() => _compile(r => r.Data.Letter > 'a')).Throws<NotSupportedException>()
      .Because("PostgreSQL orders character(1) by collation and C# orders chars by code point, so the two would disagree");
  }

  [Test]
  public async Task IndexCandidate_IsTheTypedExpressionAsync() {
    var result = _compile(r => r.Data.Count == 3);

    await Assert.That(result.ReferencedJsonPaths)
      .IsEquivalentTo([new ReferencedJsonPath(TABLE, "((data ->> 'Count')::integer)")]);
  }

  [Test]
  public async Task TypedCorrelation_OfAGuidMemberWithTheRowId_ComparesTwoUuidsAsync() {
    var result = _compile(r => r.Data.Reference == r.Id);

    await Assert.That(result.SqlFragment).IsEqualTo("((data ->> 'Reference')::uuid) = id")
      .Because("PostgreSQL refuses uuid = text, so a Guid member compared with the row id is read as a uuid");
  }
}
