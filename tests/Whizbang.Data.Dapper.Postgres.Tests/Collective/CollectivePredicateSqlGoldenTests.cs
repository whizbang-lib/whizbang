// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Postgres.Collective;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// The SQL and parameters the collective predicate compiler writes for a corpus that takes every member kind through
/// every comparison form, pinned byte for byte in <c>Collective/CollectivePredicateSqlGolden.txt</c> (#3166). The member
/// SQL the compiler builds is shared with the GraphQL SQL provider; this is the proof that sharing it changed nothing
/// the collective apply writes.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectivePredicateSqlCompiler.cs</code-under-test>
public class CollectivePredicateSqlGoldenTests {
  private const string TABLE = "wh_per_golden";

  static CollectivePredicateSqlGoldenTests() {
    PerspectiveMemberDefaultRegistry.Register(typeof(GoldenModel), nameof(GoldenModel.Status), "Draft");
    PerspectiveMemberDefaultRegistry.Register(typeof(GoldenModel), nameof(GoldenModel.Ordinal), 0L);
    PerspectivePhysicalFieldRegistry.Register(typeof(GoldenModel), nameof(GoldenModel.Lane), "lane", FieldStorageMode.Split);
    PerspectivePhysicalFieldRegistry.Register(typeof(GoldenModel), nameof(GoldenModel.Rank), "rank", FieldStorageMode.Split);
    PerspectiveMemberDefaultRegistry.Register(typeof(GoldenModel), nameof(GoldenModel.Rank), 0L);
    PerspectivePhysicalFieldRegistry.Register(typeof(GoldenModel), nameof(GoldenModel.Listed), "listed", FieldStorageMode.Split);
    PerspectivePhysicalFieldRegistry.Register(typeof(GoldenModel), nameof(GoldenModel.Tier), "tier", FieldStorageMode.Extracted, scalarType: typeof(int));
  }

  public enum GoldenKind { Draft, Approved, Archived }

  [SuppressIndexAdvisory("A compiler corpus; no table is created.")]
  public sealed class GoldenModel {
    public string Status { get; set; } = "Draft";
    public string? Note { get; set; }
    public int Count { get; set; }
    public int? MaybeCount { get; set; }
    public long Ordinal { get; set; }
    public decimal Price { get; set; }
    public double Ratio { get; set; }
    public float Weight { get; set; }
    public bool Active { get; set; }
    public bool? MaybeActive { get; set; }
    public Guid Reference { get; set; }
    public Guid? MaybeReference { get; set; }
    public char Grade { get; set; }
    public char? MaybeGrade { get; set; }
    public GoldenKind Kind { get; set; }
    public GoldenKind? MaybeKind { get; set; }
    public DapperProbeId Probe { get; set; }
    public DapperProbeId? MaybeProbe { get; set; }
    public DateTime When { get; set; }
    public DateTime? MaybeWhen { get; set; }
    public DateTimeOffset At { get; set; }
    public DateOnly Day { get; set; }
    public TimeOnly Time { get; set; }
    public TimeSpan Span { get; set; }
    public ulong Huge { get; set; }
    public short Small { get; set; }
    public string Lane { get; set; } = "";
    public long Rank { get; set; }
    public DateTime Listed { get; set; }
    public GoldenKind Tier { get; set; }
  }

  [SuppressIndexAdvisory("A compiler corpus; no table is created.")]
  public sealed class GoldenSibling {
    public string Status { get; set; } = "";
    public int Count { get; set; }
    public DapperProbeId Probe { get; set; }
  }

  private static readonly Guid _guid = Guid.Parse("01900000-0000-7000-8000-000000000001");
  private static readonly DapperProbeId _probe = DapperProbeId.From(Guid.Parse("01900000-0000-7000-8000-000000000002"));
  private static readonly DateTime _when = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

  /// <summary>The corpus: a name and a predicate per entry.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "Negated forms are corpus entries.")]
  public static IEnumerable<(string Name, Expression<Func<PerspectiveRow<GoldenModel>, bool>> Filter)> Corpus() {
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(GoldenSibling)] = "wh_per_golden_sibling" });
    string[] statuses = ["Draft", "Approved"];
    string?[] notesWithNull = ["a", null];
    string?[] onlyNull = [null];
    int[] counts = [1, 2];
    int?[] maybeCounts = [1, null];
    GoldenKind[] kinds = [GoldenKind.Draft, GoldenKind.Archived];
    char[] grades = ['A', 'B'];
    DapperProbeId[] probes = [_probe];
    Guid[] guids = [_guid];
    var empty = Array.Empty<string>();
    var lanes = new List<string> { "fast", "slow" };
    string? nullNote = null;

#pragma warning disable RCS1068
    yield return ("string-eq", r => r.Data.Note == "a");
    yield return ("string-neq", r => r.Data.Note != "a");
    yield return ("string-eq-null", r => r.Data.Note == null);
    yield return ("string-neq-null", r => r.Data.Note != null);
    yield return ("string-eq-captured-null", r => r.Data.Note == nullNote);
    yield return ("string-not-eq", r => !(r.Data.Note == "a"));
    yield return ("defaulted-eq-default", r => r.Data.Status == "Draft");
    yield return ("defaulted-eq-other", r => r.Data.Status == "Approved");
    yield return ("defaulted-neq-default", r => r.Data.Status != "Draft");
    yield return ("defaulted-neq-other", r => r.Data.Status != "Approved");
    yield return ("defaulted-eq-null", r => r.Data.Status == null);
    yield return ("defaulted-neq-null", r => r.Data.Status != null);
    yield return ("defaulted-not-eq", r => !(r.Data.Status == "Approved"));
    yield return ("defaulted-in", r => statuses.Contains(r.Data.Status));
    yield return ("defaulted-not-in", r => !statuses.Contains(r.Data.Status));
    yield return ("string-in-with-null", r => notesWithNull.Contains(r.Data.Note));
    yield return ("string-in-only-null", r => onlyNull.Contains(r.Data.Note));
    yield return ("string-not-in-with-null", r => !notesWithNull.Contains(r.Data.Note));
    yield return ("string-in-empty", r => empty.Contains(r.Data.Note));
    yield return ("string-in-list", r => lanes.Contains(r.Data.Note!));
    yield return ("int-eq", r => r.Data.Count == 3);
    yield return ("int-neq", r => r.Data.Count != 3);
    yield return ("int-in", r => counts.Contains(r.Data.Count));
    yield return ("int-lt", r => r.Data.Count < 3);
    yield return ("int-gte-reversed", r => 3 >= r.Data.Count);
    yield return ("int-not-gt", r => !(r.Data.Count > 3));
    yield return ("maybe-int-eq", r => r.Data.MaybeCount == 3);
    yield return ("maybe-int-neq", r => r.Data.MaybeCount != 3);
    yield return ("maybe-int-eq-null", r => r.Data.MaybeCount == null);
    yield return ("maybe-int-lt", r => r.Data.MaybeCount < 3);
    yield return ("maybe-int-not-lt", r => !(r.Data.MaybeCount < 3));
    yield return ("maybe-int-coalesce-lt", r => (r.Data.MaybeCount ?? 0) < 3);
    yield return ("maybe-int-coalesce-gt", r => (r.Data.MaybeCount ?? 0) > 3);
    yield return ("maybe-int-in-with-null", r => maybeCounts.Contains(r.Data.MaybeCount));
    yield return ("long-defaulted-lt", r => r.Data.Ordinal < 5);
    yield return ("long-defaulted-gt", r => r.Data.Ordinal > 5);
    yield return ("long-defaulted-eq", r => r.Data.Ordinal == 0);
    yield return ("decimal-gt", r => r.Data.Price > 2.5m);
    yield return ("decimal-eq", r => r.Data.Price == 2.5m);
    yield return ("double-lte", r => r.Data.Ratio <= 1.5);
    yield return ("float-gt", r => r.Data.Weight > 1.25f);
    yield return ("short-gt", r => r.Data.Small > 2);
    yield return ("ulong-gt", r => r.Data.Huge > 5UL);
#pragma warning disable RCS1049, RCS1033, S1125 // an equality with a bool literal is the corpus shape; a bare member is not a predicate it compiles
    yield return ("bool-eq", r => r.Data.Active == true);
    yield return ("bool-eq-false", r => r.Data.Active == false);
#pragma warning restore RCS1049, RCS1033, S1125
    yield return ("maybe-bool-eq-null", r => r.Data.MaybeActive == null);
    yield return ("maybe-bool-neq", r => r.Data.MaybeActive != true);
    yield return ("guid-eq", r => r.Data.Reference == _guid);
    yield return ("guid-in", r => guids.Contains(r.Data.Reference));
    yield return ("maybe-guid-neq", r => r.Data.MaybeReference != _guid);
    yield return ("char-eq", r => r.Data.Grade == 'A');
    yield return ("char-neq", r => r.Data.Grade != 'A');
    yield return ("char-lt", r => r.Data.Grade < 'C');
    yield return ("char-in", r => grades.Contains(r.Data.Grade));
    yield return ("maybe-char-eq", r => r.Data.MaybeGrade == 'A');
    yield return ("enum-eq", r => r.Data.Kind == GoldenKind.Approved);
    yield return ("enum-neq", r => r.Data.Kind != GoldenKind.Approved);
    yield return ("enum-in", r => kinds.Contains(r.Data.Kind));
    yield return ("enum-gt", r => r.Data.Kind > GoldenKind.Draft);
    yield return ("maybe-enum-eq-null", r => r.Data.MaybeKind == null);
    yield return ("maybe-enum-eq", r => r.Data.MaybeKind == GoldenKind.Archived);
    yield return ("strong-id-eq", r => r.Data.Probe == _probe);
    yield return ("strong-id-neq", r => r.Data.Probe != _probe);
    yield return ("strong-id-in", r => probes.Contains(r.Data.Probe));
    yield return ("maybe-strong-id-eq-null", r => r.Data.MaybeProbe == null);
    yield return ("maybe-strong-id-eq", r => r.Data.MaybeProbe == _probe);
    yield return ("datetime-gt", r => r.Data.When > _when);
    yield return ("datetime-eq", r => r.Data.When == _when);
    yield return ("maybe-datetime-lt", r => r.Data.MaybeWhen < _when);
    yield return ("datetimeoffset-gte", r => r.Data.At >= new DateTimeOffset(_when));
    yield return ("dateonly-lt", r => r.Data.Day < new DateOnly(2026, 2, 1));
    yield return ("timeonly-gt", r => r.Data.Time > new TimeOnly(9, 30));
    yield return ("timespan-gt", r => r.Data.Span > TimeSpan.FromMinutes(90));
    yield return ("physical-eq", r => r.Data.Lane == "fast");
    yield return ("physical-neq", r => r.Data.Lane != "fast");
    yield return ("physical-in", r => lanes.Contains(r.Data.Lane));
    yield return ("physical-defaulted-lt", r => r.Data.Rank < 5);
    yield return ("physical-defaulted-eq", r => r.Data.Rank == 0);
    yield return ("physical-temporal-gt", r => r.Data.Listed > _when);
    yield return ("physical-enum-eq", r => r.Data.Tier == GoldenKind.Approved);
    yield return ("physical-enum-in", r => kinds.Contains(r.Data.Tier));
    yield return ("scope-tenant-eq", r => r.Scope.TenantId == "tenant-a");
    yield return ("scope-user-neq", r => r.Scope.UserId != "user-a");
    yield return ("row-id-eq", r => r.Id == _guid);
    yield return ("text-ordering-refused", r => r.Data.Note!.Length > 2);
    yield return ("disjunction-refused", r => r.Data.Count == 1 || r.Data.Count == 2);
    yield return ("member-eq-member", r => r.Data.Count == r.Data.MaybeCount);
    yield return ("member-neq-member", r => r.Data.Note != r.Data.Status);
    yield return ("member-lt-member", r => r.Data.Count < r.Data.Ordinal);
    yield return ("not-member-eq-member", r => !(r.Data.Note == r.Data.Status));
    yield return ("and-chain", r => r.Data.Count > 1 && r.Data.Note == "a" && r.Scope.TenantId == "tenant-a");
    yield return ("exists", r => q.Of<GoldenSibling>().Any(s => s.Id == r.Id && s.Data.Status == "Draft"));
    yield return ("not-exists", r => !q.Of<GoldenSibling>().Any(s => s.Id == r.Id && s.Data.Count > 2));
    yield return ("exists-strong-id", r => q.Of<GoldenSibling>().Any(s => s.Id == r.Id && s.Data.Probe == r.Data.Probe));
    yield return ("exists-in", r => q.Of<GoldenSibling>().Any(s => s.Id == r.Id && statuses.Contains(s.Data.Status)));
#pragma warning restore RCS1068
  }

  /// <summary>The corpus rendered: each entry's name, SQL, parameters in order, and the index candidates it records.</summary>
  public static string Render() {
    var text = new StringBuilder();
    foreach (var (name, filter) in Corpus()) {
      text.Append("## ").Append(name).Append('\n');
      CollectivePredicateSqlCompiler<GoldenModel>.CompiledWhereClause compiled;
      try {
        compiled = CollectivePredicateSqlCompiler<GoldenModel>.Compile(filter, "where", TABLE);
      } catch (NotSupportedException refused) {
        // A refusal is pinned too: the shared member SQL must refuse what the compiler refused, with the same message.
        text.Append("refused: ").Append(refused.Message).Append('\n');
        continue;
      }
      text.Append(compiled.SqlFragment).Append('\n');
      foreach (var (key, value) in compiled.Parameters) {
        text.Append("  @").Append(key).Append(" = ").Append(_render(value)).Append('\n');
      }
      foreach (var path in compiled.ReferencedJsonPaths) {
        text.Append("  ref ").Append(path.Table).Append(' ').Append(path.ColumnExpression).Append('\n');
      }
    }
    return text.ToString();
  }

  private static string _render(object? value) => value switch {
    null => "null",
    string s => "\"" + s + "\" (string)",
    IFormattable f => f.ToString(null, CultureInfo.InvariantCulture) + " (" + value.GetType().Name + ")",
    _ => value + " (" + value.GetType().Name + ")",
  };

  [Test]
  public async Task Compile_TheCorpus_WritesThePinnedSqlByteForByteAsync() {
    var pinnedPath = Path.Combine(AppContext.BaseDirectory, "Collective", "CollectivePredicateSqlGolden.txt");
    var pinned = File.Exists(pinnedPath) ? (await File.ReadAllTextAsync(pinnedPath)).Replace("\r\n", "\n", StringComparison.Ordinal) : "";

    var actual = Render();

    await Assert.That(actual).IsEqualTo(pinned)
      .Because($"the compiled SQL changed; it is now:\n-----BEGIN GOLDEN-----\n{actual}-----END GOLDEN-----");
  }
}
