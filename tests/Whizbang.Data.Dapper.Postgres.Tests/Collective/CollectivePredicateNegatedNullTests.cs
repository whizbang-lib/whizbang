// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707, RCS1068, S1940 // underscored test names; the negations are the shapes under test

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
/// Unit tests (no database) for an inequality, or an equality under <c>!</c>, on a member that can read as NULL (#3000).
/// C# compares a null by value: <c>null != "a"</c> is true and <c>null == null</c> is true. SQL compares it as unknown:
/// <c>NULL &lt;&gt; 'a'</c> and <c>NULL = NULL</c> are NULL, and <c>NOT (NULL)</c> is NULL, so the row leaves the cohort
/// the replay keeps it in. A positive equality against a value is left exactly as it is, the form an index answers.
/// <c>CollectiveNegatedNullTests</c> and <c>DapperCollectiveNegatedNullTests</c> run the shapes against a database
/// and the replay.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
public class CollectivePredicateNegatedNullTests {
  private const string TABLE = "wh_per_negated_null_sql";
  private static readonly Guid _id = Guid.Parse("01938a4e-0000-7000-8000-000000003000");

  static CollectivePredicateNegatedNullTests() {
    // What the perspective runner's [ModuleInitializer] registers. The model is this class's own.
    PerspectiveMemberDefaultRegistry.Register(typeof(NullModel), nameof(NullModel.Status), "Draft");
    PerspectivePhysicalFieldRegistry.Register(typeof(NullModel), nameof(NullModel.Score), "score", FieldStorageMode.Split);
  }

  [SuppressIndexAdvisory("test fixture; compiled to SQL text, never queried")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  private sealed class NullModel {
    public string? Note { get; init; }
    public string? Other { get; init; }
    public string Status { get; init; } = "Draft";
    public char? Letter { get; init; }
    public int? Score { get; init; }
    public Guid? Ref { get; init; }
  }

  [SuppressIndexAdvisory("test fixture; compiled to SQL text, never queried")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "Read by the expression tree under test.")]
  private sealed class SiblingModel {
    public string? Note { get; init; }
  }

  private static CollectivePredicateSqlCompiler<NullModel>.CompiledWhereClause _compile(
      Expression<Func<PerspectiveRow<NullModel>, bool>> filter) =>
    CollectivePredicateSqlCompiler<NullModel>.Compile(filter, outerTableName: TABLE);

  private static (Expression<Func<PerspectiveRow<NullModel>, bool>> Filter, string Sql) _case(string name) {
    var id = _id;
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(SiblingModel)] = "wh_per_sibling" });
    return name switch {
      "nullable !=" => (r => r.Data.Note != "a", "(data->>'Note' <> @where_note OR data->>'Note' IS NULL)"),
      "nullable !(==)" => (r => !(r.Data.Note == "a"), "NOT (COALESCE(data->>'Note' = @where_note, FALSE))"),
      "nullable ==" => (r => r.Data.Note == "a", "data->>'Note' = @where_note"),
      "nullable != null" => (r => r.Data.Note != null, "data->>'Note' IS NOT NULL"),
      "nullable !(== null)" => (r => !(r.Data.Note == null), "NOT (data->>'Note' IS NULL)"),
      "defaulted != the default" => (r => r.Data.Status != "Draft", "data->>'Status' <> @where_status"),
      "defaulted != another" => (r => r.Data.Status != "X", "(data->>'Status' <> @where_status OR data->>'Status' IS NULL)"),
      "defaulted !(==)" => (r => !(r.Data.Status == "Draft"),
        "NOT (COALESCE(data->>'Status', @where_status_else) = @where_status)"),
      "char !=" => (r => r.Data.Letter != 'z',
        "(((data ->> 'Letter')::character(1)) <> @where_letter::character(1) OR ((data ->> 'Letter')::character(1)) IS NULL)"),
      "char !(==)" => (r => !(r.Data.Letter == 'z'),
        "NOT (COALESCE(((data ->> 'Letter')::character(1)) = @where_letter::character(1), FALSE))"),
      "physical !=" => (r => r.Data.Score != 3, "(\"score\" <> @where_score OR \"score\" IS NULL)"),
      "physical !(==)" => (r => !(r.Data.Score == 3), "NOT (COALESCE(\"score\" = @where_score, FALSE))"),
      "row id !=" => (r => r.Id != id, "id <> @where_id"),
      "row id !(==)" => (r => !(r.Id == id), "NOT (id = @where_id)"),
      "members ==" => (r => r.Data.Note == r.Data.Other,
        "(data->>'Note' = data->>'Other' OR (data->>'Note' IS NULL AND data->>'Other' IS NULL))"),
      "members !=" => (r => r.Data.Note != r.Data.Other, "data->>'Note' IS DISTINCT FROM data->>'Other'"),
      "members !(==)" => (r => !(r.Data.Note == r.Data.Other), "NOT (data->>'Note' IS NOT DISTINCT FROM data->>'Other')"),
      "member != defaulted member" => (r => r.Data.Note != r.Data.Status,
        "data->>'Note' IS DISTINCT FROM COALESCE(data->>'Status', @where_status_else)"),
      "defaulted member != member" => (r => r.Data.Status != r.Data.Note,
        "COALESCE(data->>'Status', @where_status_else) IS DISTINCT FROM data->>'Note'"),
      "member == defaulted member" => (r => r.Data.Note == r.Data.Status,
        "(data->>'Note' = data->>'Status' OR (data->>'Status' IS NULL AND data->>'Note' = @where_status_else))"),
      "member != row id" => (r => r.Data.Ref != r.Id, "((data ->> 'Ref')::uuid) IS DISTINCT FROM id"),
      "member == row id" => (r => r.Data.Ref == r.Id, "((data ->> 'Ref')::uuid) = id"),
      "and under not" => (r => !(r.Data.Note == "a" && r.Data.Score == 3),
        "NOT ((COALESCE(data->>'Note' = @where_note, FALSE) AND COALESCE(\"score\" = @where_score, FALSE)))"),
      _ => (r => !q.Of<SiblingModel>().Any(s => s.Id == r.Id && s.Data.Note == "a"),
        "NOT (EXISTS (SELECT 1 FROM wh_per_sibling s WHERE (s.id = wh_per_negated_null_sql.id AND s.data->>'Note' = @where_note)))"),
    };
  }

  [Test]
  [Arguments("nullable !=")]
  [Arguments("nullable !(==)")]
  [Arguments("nullable ==")]
  [Arguments("nullable != null")]
  [Arguments("nullable !(== null)")]
  [Arguments("defaulted != the default")]
  [Arguments("defaulted != another")]
  [Arguments("defaulted !(==)")]
  [Arguments("char !=")]
  [Arguments("char !(==)")]
  [Arguments("physical !=")]
  [Arguments("physical !(==)")]
  [Arguments("row id !=")]
  [Arguments("row id !(==)")]
  [Arguments("members ==")]
  [Arguments("members !=")]
  [Arguments("members !(==)")]
  [Arguments("member != defaulted member")]
  [Arguments("defaulted member != member")]
  [Arguments("member == defaulted member")]
  [Arguments("member != row id")]
  [Arguments("member == row id")]
  [Arguments("and under not")]
  [Arguments("not exists")]
  public async Task AComparison_IsNullSafeWhereCSharpAndSqlDisagreeAboutANullAsync(string name) {
    var (filter, sql) = _case(name);

    var result = _compile(filter);

    await Assert.That(result.SqlFragment).IsEqualTo(sql).Because(name);
  }
}
