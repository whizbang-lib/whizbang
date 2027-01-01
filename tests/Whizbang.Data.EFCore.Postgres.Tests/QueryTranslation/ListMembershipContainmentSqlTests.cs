// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// #3318: a filter on a list member of a perspective document, <c>r.Data.Tags.Contains(tag)</c>, compiles to
/// containment of the root document, <c>data @&gt; {"Tags": [tag]}</c>, which the GIN index on the column answers. The
/// provider compiles it to <c>(data -&gt; 'Tags') @&gt; to_jsonb(tag)</c>, a containment test of the extracted list that
/// no index on the column can answer. Each shape the rewrite cannot reproduce exactly keeps the provider's form.
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment#list-membership</docs>
[Category("Shard1")]
[NotInParallel] // Switches the process-wide containment mode every perspective query compiles under: runs alone.
[SuppressMessage("Readability", "RCS1118:Mark local variable as const",
  Justification = "These locals are captured into an expression tree on purpose: a const local is inlined as a literal, which turns the parameterized filter under test into a constant one.")]
public class ListMembershipContainmentSqlTests {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=listmembership;Username=u;Password=p";

  /// <summary>The provider's own form of a list membership test, read from the extracted list.</summary>
  private const string PROVIDER_FORM = "(w.data -> 'Tags') @> ";

  [SuppressIndexAdvisory("compile-only fixture, never run")]
  public class ListModel {
    public string Title { get; init; } = string.Empty;
    public List<string> Tags { get; init; } = [];
    public int[] Ranks { get; init; } = [];
    public List<Guid> Owners { get; init; } = [];
    public List<string>? MaybeTags { get; init; }
    public ListAddress Address { get; init; } = new();
    public List<ListItem> Items { get; init; } = [];
  }

  public class ListAddress {
    public List<string> Zones { get; init; } = [];
  }

  public class ListItem {
    public List<string> Labels { get; init; } = [];
  }

  /// <summary>The model, opted into the containment rewrite.</summary>
  private class ListDbContext(DbContextOptions options) : DbContext(options) {
    /// <summary>Whether the model opts into the rewrite; a separate context type, since a model is cached per type.</summary>
    protected virtual bool OptedIn => true;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<ListModel>>(entity => {
        entity.ToTable("wh_per_list_membership");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexProperty(p => p.Address);
          d.ComplexCollection(p => p.Items);
        });
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.Version).HasColumnName("version").IsRequired();
      });

      if (OptedIn) {
        modelBuilder.UseWhizbangJsonbContainment();
      }
    }
  }

  // Entity Framework caches a compiled query per service provider and model, and the containment mode is process wide,
  // so each mode compiles under a context type of its own: one shape compiled under one mode would otherwise be returned
  // unchanged under the next, and the test would assert the first mode's output.
  private sealed class TranslatedTreeDbContext(DbContextOptions options) : ListDbContext(options);

  private sealed class OffDbContext(DbContextOptions options) : ListDbContext(options);

  /// <summary>The same model, not opted in.</summary>
  private sealed class NotOptedInDbContext(DbContextOptions options) : ListDbContext(options) {
    protected override bool OptedIn => false;
  }

  /// <summary>Not opted in, under the translated-tree mode.</summary>
  private sealed class NotOptedInTranslatedTreeDbContext(DbContextOptions options) : ListDbContext(options) {
    protected override bool OptedIn => false;
  }

  /// <summary>Counts this fixture's compilations: the proof each containment mode compiles its own query.</summary>
  private static readonly QueryCompilationCounter _compilations = new();

  /// <summary>The shipped registration: the generated one calls both.</summary>
  private static readonly DbContextOptions _options = new DbContextOptionsBuilder<ListDbContext>()
    .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
    .UseWhizbangPhysicalFields()
    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
    .AddInterceptors(_compilations)
    .Options;

  /// <summary>The mode is process static: put back after every test, for the classes that run after this one.</summary>
  [After(Test)]
  public void RestoreTheContainmentMode() => JsonbContainmentSwitch.Reset();

  /// <summary>Both mechanisms that rewrite equalities; list membership is rewritten under either.</summary>
  public static IEnumerable<ContainmentMode> RewritingModes() => [ContainmentMode.ExpressionTree, ContainmentMode.TranslatedTree];

  private static ListDbContext _context(ContainmentMode mode, bool optedIn = true) {
    JsonbContainmentSwitch.SetMode(mode);
    return (mode, optedIn) switch {
      (ContainmentMode.Off, _) => new OffDbContext(_options),
      (ContainmentMode.TranslatedTree, true) => new TranslatedTreeDbContext(_options),
      (ContainmentMode.TranslatedTree, false) => new NotOptedInTranslatedTreeDbContext(_options),
      (_, true) => new ListDbContext(_options),
      (_, false) => new NotOptedInDbContext(_options),
    };
  }

  private static string _sql(ContainmentMode mode, Func<IQueryable<PerspectiveRow<ListModel>>, IQueryable<PerspectiveRow<ListModel>>> shape,
      bool optedIn = true) {
    using var db = _context(mode, optedIn);
    return shape(db.Set<PerspectiveRow<ListModel>>()).ToQueryString();
  }

  // ========================================
  // Rewritten
  // ========================================

  /// <summary>A captured value: the root document holds the list with the one element.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AListMember_ContainingAParameter_IsRootContainmentAsync(ContainmentMode mode) {
    var tag = "t7";

    var sql = _sql(mode, rows => rows.Where(r => r.Data.Tags.Contains(tag)));

    await Assert.That(sql).Contains("WHERE w.data @> jsonb_build_object('Tags', jsonb_build_array(to_jsonb(@tag)))").Because(sql);
    await Assert.That(sql).DoesNotContain(PROVIDER_FORM).Because(sql);
  }

  /// <summary>A literal: the same document, built from the literal.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AListMember_ContainingALiteral_IsRootContainmentAsync(ContainmentMode mode) {
    var sql = _sql(mode, rows => rows.Where(r => r.Data.Tags.Contains("t7")));

    await Assert.That(sql).Contains("WHERE w.data @> jsonb_build_object('Tags', jsonb_build_array(to_jsonb('t7'::text)))").Because(sql);
  }

  /// <summary>An array of numbers and a list of identifiers, as the element types other than text.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task ListsOfNumbersAndIdentifiers_AreRootContainmentAsync(ContainmentMode mode) {
    var rank = 3;
    var owner = Guid.Parse("01900000-0000-7000-8000-000000000001");

    var ranks = _sql(mode, rows => rows.Where(r => r.Data.Ranks.Contains(rank)));
    var owners = _sql(mode, rows => rows.Where(r => r.Data.Owners.Contains(owner)));

    await Assert.That(ranks).Contains("WHERE w.data @> jsonb_build_object('Ranks', jsonb_build_array(").Because(ranks);
    await Assert.That(owners).Contains("WHERE w.data @> jsonb_build_object('Owners', jsonb_build_array(").Because(owners);
  }

  /// <summary>A list inside a nested object: one object per path segment, the list at the end.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AListInANestedObject_IsRootContainmentAsync(ContainmentMode mode) {
    var zone = "z1";

    var sql = _sql(mode, rows => rows.Where(r => r.Data.Address.Zones.Contains(zone)));

    await Assert.That(sql)
      .Contains("WHERE w.data @> jsonb_build_object('Address', jsonb_build_object('Zones', jsonb_build_array(to_jsonb(@zone))))")
      .Because(sql);
  }

  /// <summary>Beside another filter, each operand is rewritten on its own.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AListMember_BesideAnotherFilter_IsRootContainmentAsync(ContainmentMode mode) {
    var tag = "t7";
    var title = "a";

    var sql = _sql(mode, rows => rows.Where(r => r.Data.Title == title && r.Data.Tags.Contains(tag)));

    await Assert.That(sql).Contains("w.data @> jsonb_build_object('Tags', jsonb_build_array(to_jsonb(@tag)))").Because(sql);
    await Assert.That(sql).DoesNotContain(PROVIDER_FORM).Because(sql);
  }

  /// <summary>
  /// A null value, captured or written into the query: the root document holds the list with one JSON null (#3322). The
  /// provider's <c>to_jsonb(NULL)</c> has no type, and the database refuses it.
  /// </summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task ANullValue_IsRootContainmentOfAJsonNullAsync(ContainmentMode mode) {
    string? tag = null;

    var captured = _sql(mode, rows => rows.Where(r => r.Data.Tags.Contains(tag!)));
    var literal = _sql(mode, rows => rows.Where(r => r.Data.Tags.Contains(null!)));

    await Assert.That(captured).Contains("WHERE w.data @> jsonb_build_object('Tags', jsonb_build_array(NULL))").Because(captured);
    await Assert.That(literal).Contains("WHERE w.data @> jsonb_build_object('Tags', jsonb_build_array(NULL))").Because(literal);
  }

  /// <summary>
  /// Where the test is not reshaped, a null is asked for inside the extracted list, <c>list @&gt; [null]</c>, which a list
  /// that is itself a JSON null does not hold: negated, projected, in a collection element, or with the rewrite off.
  /// </summary>
  [Test]
  public async Task ANullValue_WhereTheTestIsNotReshaped_IsAskedForInsideTheListAsync() {
    string? tag = null;
    await using var db = _context(ContainmentMode.ExpressionTree);

    var negated = _sql(ContainmentMode.ExpressionTree, rows => rows.Where(r => !r.Data.Tags.Contains(tag!)));
    var projected = db.Set<PerspectiveRow<ListModel>>().Select(r => r.Data.Tags.Contains(tag!)).ToQueryString();
    var element = _sql(ContainmentMode.ExpressionTree, rows => rows.Where(r => r.Data.Items.Any(i => i.Labels.Contains(tag!))));
    var off = _sql(ContainmentMode.Off, rows => rows.Where(r => r.Data.Tags.Contains(tag!)));

    foreach (var sql in (string[])[negated, projected, element, off]) {
      await Assert.That(sql).Contains("@> jsonb_build_array(NULL)").Because(sql);
      await Assert.That(sql).DoesNotContain("to_jsonb(NULL").Because(sql);
    }
  }

  // ========================================
  // Left as the provider compiles it
  // ========================================

  /// <summary>
  /// Under negation: an absent list is null in the provider's form and excludes the row, and false in root containment,
  /// which a negation turns into a match.
  /// </summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task ANegatedMembership_KeepsTheProvidersFormAsync(ContainmentMode mode) {
    var tag = "t7";

    var sql = _sql(mode, rows => rows.Where(r => !r.Data.Tags.Contains(tag)));

    await Assert.That(sql).Contains(PROVIDER_FORM).Because(sql);
    await Assert.That(sql).DoesNotContain("jsonb_build_array").Because(sql);
  }

  /// <summary>A value read from the row itself is not a value the document can be built from.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AValueFromTheRow_KeepsTheProvidersFormAsync(ContainmentMode mode) {
    var sql = _sql(mode, rows => rows.Where(r => r.Data.Tags.Contains(r.Data.Title)));

    await Assert.That(sql).Contains(PROVIDER_FORM).Because(sql);
    await Assert.That(sql).DoesNotContain("jsonb_build_array").Because(sql);
  }

  /// <summary>
  /// A list inside an element of a collection is read from the element, not from the column, and no single document of
  /// the row says "some element's list holds this".
  /// </summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AListInsideACollectionElement_KeepsTheProvidersFormAsync(ContainmentMode mode) {
    var label = "l1";

    var sql = _sql(mode, rows => rows.Where(r => r.Data.Items.Any(i => i.Labels.Contains(label))));

    await Assert.That(sql).DoesNotContain("jsonb_build_array").Because(sql);
  }

  /// <summary>In a projection the test's own value is returned, where an absent list reads null in one form and false in the other.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AMembershipInAProjection_KeepsTheProvidersFormAsync(ContainmentMode mode) {
    var tag = "t7";
    await using var db = _context(mode);

    var sql = db.Set<PerspectiveRow<ListModel>>().Select(r => r.Data.Tags.Contains(tag)).ToQueryString();

    await Assert.That(sql).DoesNotContain("jsonb_build_array").Because(sql);
  }

  /// <summary>With the rewrite switched off, nothing is rewritten.</summary>
  [Test]
  public async Task WithTheRewriteOff_KeepsTheProvidersFormAsync() {
    var tag = "t7";

    var sql = _sql(ContainmentMode.Off, rows => rows.Where(r => r.Data.Tags.Contains(tag)));

    await Assert.That(sql).Contains(PROVIDER_FORM).Because(sql);
    await Assert.That(sql).DoesNotContain("jsonb_build_array").Because(sql);
  }

  /// <summary>A model that has not opted into the containment rewrite is not rewritten.</summary>
  [Test]
  [MethodDataSource(nameof(RewritingModes))]
  public async Task AModelNotOptedIn_KeepsTheProvidersFormAsync(ContainmentMode mode) {
    var tag = "t7";

    var sql = _sql(mode, rows => rows.Where(r => r.Data.Tags.Contains(tag)), optedIn: false);

    await Assert.That(sql).Contains(PROVIDER_FORM).Because(sql);
    await Assert.That(sql).DoesNotContain("jsonb_build_array").Because(sql);
  }

  /// <summary>
  /// Each containment mode this fixture selects compiles its own query, rather than being served the query another mode
  /// compiled, so each mode's cases assert that mode's SQL.
  /// </summary>
  [Test]
  public async Task EachContainmentMode_CompilesItsOwnQueryAsync() =>
    await ContainmentModeIsolationAssert.EachModeCompilesItsOwnQueryAsync(
      _compilations, mode => _sql(mode, rows => rows.Where(r => r.Version == 4141).Take(41)), [ContainmentMode.Off, ContainmentMode.ExpressionTree, ContainmentMode.TranslatedTree]);
}
