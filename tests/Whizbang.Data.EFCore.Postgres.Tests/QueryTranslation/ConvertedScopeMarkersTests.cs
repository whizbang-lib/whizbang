// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

// The query shapes under test are written the way a consumer writes them, culture-default comparisons included.
#pragma warning disable CA1310

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>The model of the marker fixture.</summary>
[SuppressIndexAdvisory("marker fixture: SQL only, no rows")]
public class ScopeMarkerModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>
/// The converted scope's markers and table functions (dotnet/efcore#40026, #3297) are only valid inside a query, and a
/// context that does not map the table functions leaves the queries they serve as Entity Framework reports them.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ConvertedScopeMembers.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ConvertedScopeQueryRewriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveScopeTables.cs</code-under-test>
[Category("Shard1")]
public class ConvertedScopeMarkersTests {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=scope-markers;Username=u;Password=p";

  /// <summary>A converted scope in a context built without the Whizbang infrastructure: no table functions.</summary>
  private sealed class UnmappedContext(DbContextOptions<UnmappedContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<ScopeMarkerModel>>(entity => {
        entity.ToTable("wh_per_scope_markers");
        entity.HasKey(e => e.Id);
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        PerspectiveScopeMapping.Map(entity);
      });
  }

  private static UnmappedContext _unmapped() =>
    new(new DbContextOptionsBuilder<UnmappedContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  [Test]
  public async Task TheMarkers_OutsideAQuery_ThrowAsync() {
    var scope = new PerspectiveScope();

    await Assert.That(() => ConvertedScopeMembers.AnyAllowedPrincipal(scope, ["a"])).Throws<NotSupportedException>();
    await Assert.That(() => ConvertedScopeMembers.HasAllowedPrincipal(scope, "a")).Throws<NotSupportedException>();
    await Assert.That(() => ConvertedScopeMembers.HasExtensionKey(scope, "k")).Throws<NotSupportedException>();
    await Assert.That(() => ConvertedScopeMembers.HasExtensionValue(scope, "v")).Throws<NotSupportedException>();
    await Assert.That(() => ConvertedScopeMembers.HasExtension(scope, "k", "v")).Throws<NotSupportedException>();
    await Assert.That(() => ConvertedScopeMembers.Count(scope, "ex")).Throws<NotSupportedException>();
    await Assert.That(() => ConvertedScopeMembers.Column(scope)).Throws<NotSupportedException>();
  }

  [Test]
  public async Task TheTableFunctions_OutsideAQuery_ThrowAsync() {
    await Assert.That(() => PerspectiveScopeTables.Extensions("{}")).Throws<NotSupportedException>();
    await Assert.That(() => PerspectiveScopeTables.AllowedPrincipals("{}")).Throws<NotSupportedException>();
  }

  /// <summary>The column marker over something other than a column casts it to jsonb text.</summary>
  [Test]
  public async Task EmitColumn_OfAnExpressionThatIsNotAColumn_CastsItAsync() {
    var value = new SqlConstantExpression("{}", typeof(string), StringTypeMapping.Default);

    var emitted = ConvertedScopeMembers.EmitColumn([value]);

    await Assert.That(emitted).IsTypeOf<SqlUnaryExpression>();
    await Assert.That(emitted.Type).IsEqualTo(typeof(string));
  }

  /// <summary>
  /// Without the table functions in the model, a collection query that needs one is left alone, and Entity Framework
  /// reports it untranslatable as it would without the rewrite; the shapes with an operator of their own still translate.
  /// </summary>
  [Test]
  public async Task WithoutTheTableFunctions_AQueryThatNeedsOne_IsLeftAloneAsync() {
    await using var context = _unmapped();
    var rows = context.Set<PerspectiveRow<ScopeMarkerModel>>();

    await Assert.That(() => rows.Where(r => r.Scope.Extensions.Any(e => e.Key.StartsWith("re"))).ToQueryString())
      .Throws<InvalidOperationException>();
    await Assert.That(() => rows.Where(r => r.Scope.AllowedPrincipals.Any(p => p.StartsWith("user:"))).ToQueryString())
      .Throws<InvalidOperationException>();
    await Assert.That(rows.Where(r => r.Scope.Extensions.Any(e => e.Key == "tier")).ToQueryString())
      .Contains("@>", StringComparison.Ordinal);
  }

  /// <summary>A method no table function can stand in for (an instance method, or one taking the list itself) is left alone.</summary>
  [Test]
  public async Task AMethodTheRowsCannotBePassedTo_IsLeftAloneAsync() {
    await using var context = new MappedContext(new DbContextOptionsBuilder<MappedContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);
    var rows = context.Set<PerspectiveRow<ScopeMarkerModel>>();

    await Assert.That(() => rows.Where(r => r.Scope.Extensions.Exists(e => e.Key == "tier")).ToQueryString())
      .Throws<InvalidOperationException>();
    await Assert.That(() => rows.Where(r => _takesTheList(r.Scope.AllowedPrincipals)).ToQueryString())
      .Throws<InvalidOperationException>();
  }

  private static bool _takesTheList(List<string> principals) => principals.Count > 0;

  /// <summary>The same row with the table functions mapped, as every generated context maps them.</summary>
  private sealed class MappedContext(DbContextOptions<MappedContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      PerspectiveScopeTables.Map(modelBuilder);
      modelBuilder.Entity<PerspectiveRow<ScopeMarkerModel>>(entity => {
        entity.ToTable("wh_per_scope_markers");
        entity.HasKey(e => e.Id);
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        PerspectiveScopeMapping.Map(entity);
      });
    }
  }
}
