// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>The model of the converted scope containment fixture.</summary>
public class ScopeContainmentModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>
/// A tenant filter on a row whose scope is one converted value (dotnet/efcore#40026, #3297) still compiles to the
/// containment test the scope's GIN index answers, in both containment mechanisms, as it did on the complex mapping.
/// </summary>
/// <remarks>
/// SQL only; the rows each shape selects are compared against a database in <c>ConvertedScopeQueryParityTests</c>, whose
/// model has not opted into containment and so pins the extraction form.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/JsonbContainment.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/Containment/ContainmentSqlRewriter.cs</code-under-test>
[Category("Shard5")]
[NotInParallel] // Switches the process-wide containment mode every perspective query compiles under: runs alone.
public class ConvertedScopeContainmentTests {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=containment;Username=u;Password=p";

  private sealed class ContainmentContext(DbContextOptions<ContainmentContext> options, bool converted) : DbContext(options) {
    public bool Converted { get; } = converted;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<ScopeContainmentModel>>(entity => {
        entity.ToTable("wh_per_scope_containment");
        entity.HasKey(e => e.Id);
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        if (Converted) {
          PerspectiveScopeMapping.Map(entity);
        } else {
          // The reference: the mapping every row had before #3297.
          entity.ComplexProperty(e => e.Scope, s => {
            s.ToJson("scope");
            s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
          });
        }
      });
      modelBuilder.UseWhizbangJsonbContainment();
    }
  }

  /// <summary>
  /// One model per mapping and per containment mode. Keyed by the mapping alone, the query compiled for a case's first
  /// mode was served from the compiled-query cache for its second, so the translated-tree case asserted the expression
  /// rewrite's SQL and the reshaping never ran; a model per mode keeps the two compilations apart.
  /// </summary>
  private sealed class ModelPerMapping : IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) =>
      (context.GetType(), ((ContainmentContext)context).Converted, JsonbContainmentSwitch.Mode, designTime);
  }

  /// <summary>Counts this fixture's compilations: the proof each containment mode compiles its own query.</summary>
  private static readonly QueryCompilationCounter _compilations = new();

  private static DbContextOptions<ContainmentContext> _options(bool reshape) {
    var builder = new DbContextOptionsBuilder<ContainmentContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ReplaceService<IModelCacheKeyFactory, ModelPerMapping>()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    if (reshape) {
      builder.UseWhizbangContainmentReshape();
    }
    return builder.AddInterceptors(_compilations).Options;
  }

  // Built once per mechanism: a fresh options instance per case would ask for a new internal service provider each time.
  private static readonly DbContextOptions<ContainmentContext> _markers = _options(reshape: false);
  private static readonly DbContextOptions<ContainmentContext> _reshape = _options(reshape: true);

  [After(Test)]
  public void RestoreTheContainmentMode() => JsonbContainmentSwitch.Reset();

  private static string _sql(bool converted, ContainmentMode mode, string? tenant) =>
    _sqlOf(converted, mode, r => r.Scope.TenantId == tenant);

  private static string _sqlOf(
      bool converted, ContainmentMode mode, Expression<Func<PerspectiveRow<ScopeContainmentModel>, bool>> predicate) {
    JsonbContainmentSwitch.SetMode(mode);
    using var context = new ContainmentContext(mode == ContainmentMode.TranslatedTree ? _reshape : _markers, converted);
    return context.Set<PerspectiveRow<ScopeContainmentModel>>().Where(predicate).ToQueryString();
  }

  /// <summary>Both mappings compile a tenant filter to containment of the scope, in either mechanism.</summary>
  [Test]
  [Arguments(ContainmentMode.ExpressionTree)]
  [Arguments(ContainmentMode.TranslatedTree)]
  public async Task ATenantFilter_IsAContainmentTestOfTheScope_OnBothMappingsAsync(ContainmentMode mode) {
    var complex = _sql(converted: false, mode, "tenant-a");
    var converted = _sql(converted: true, mode, "tenant-a");

    await Assert.That(complex).Contains("scope @>", StringComparison.Ordinal).Because("the reference: " + complex);
    await Assert.That(converted).Contains("scope @> jsonb_build_object('t', ", StringComparison.Ordinal)
      .Because("the converted scope's SQL was: " + converted);
  }

  /// <summary>A null tenant is the extraction's question, which containment cannot answer, in either mechanism.</summary>
  [Test]
  [Arguments(ContainmentMode.ExpressionTree)]
  [Arguments(ContainmentMode.TranslatedTree)]
  public async Task ANullTenant_KeepsTheExtractionAsync(ContainmentMode mode) {
    var converted = _sql(converted: true, mode, null);

    await Assert.That(converted).Contains("IS NULL", StringComparison.Ordinal);
  }

  /// <summary>
  /// Each of the scope's four text members compiles to containment under its own key, in either mechanism: the rewrite
  /// and the reshaping name all four, not only the tenant.
  /// </summary>
  [Test]
  [Arguments(ContainmentMode.ExpressionTree)]
  [Arguments(ContainmentMode.TranslatedTree)]
  public async Task EveryTextMemberOfTheScope_IsAContainmentTestUnderItsKeyAsync(ContainmentMode mode) {
    var value = "value-a";
    var user = _sqlOf(converted: true, mode, r => r.Scope.UserId == value);
    var organization = _sqlOf(converted: true, mode, r => r.Scope.OrganizationId == value);
    var customer = _sqlOf(converted: true, mode, r => r.Scope.CustomerId == value);

    await Assert.That(user).Contains("scope @> jsonb_build_object('u', ", StringComparison.Ordinal).Because(user);
    await Assert.That(organization).Contains("scope @> jsonb_build_object('o', ", StringComparison.Ordinal).Because(organization);
    await Assert.That(customer).Contains("scope @> jsonb_build_object('c', ", StringComparison.Ordinal).Because(customer);
  }

  /// <summary>
  /// A tenant written into the query is a value that cannot be null, so its containment test needs no null guard: the
  /// SQL is the containment alone, with the literal in the document.
  /// </summary>
  [Test]
  [Arguments(ContainmentMode.ExpressionTree)]
  [Arguments(ContainmentMode.TranslatedTree)]
  public async Task ALiteralTenant_IsContainmentWithoutANullGuardAsync(ContainmentMode mode) {
    var literal = _sqlOf(converted: true, mode, r => r.Scope.TenantId == "tenant-a");
    var parameter = _sql(converted: true, mode, "tenant-a");

    await Assert.That(literal).Contains("scope @> jsonb_build_object('t', 'tenant-a')", StringComparison.Ordinal).Because(literal);
    await Assert.That(literal).DoesNotContain("IS NULL", StringComparison.Ordinal).Because(literal);
    await Assert.That(literal).DoesNotContain("IS NOT NULL", StringComparison.Ordinal).Because(literal);
    await Assert.That(parameter).Contains("scope @> jsonb_build_object('t', @", StringComparison.Ordinal)
      .Because("precondition: a parameter is built into the document as a parameter: " + parameter);
  }

  /// <summary>
  /// A member read off a text member (<c>scope.TenantId.Length</c>) is not one of the scope's text members, so neither
  /// mechanism builds containment for it: containment has no key for a computed value. It is the text's length, as on the
  /// complex mapping.
  /// </summary>
  [Test]
  [Arguments(ContainmentMode.ExpressionTree)]
  [Arguments(ContainmentMode.TranslatedTree)]
  public async Task AMemberOfATextMember_IsNotContainmentAsync(ContainmentMode mode) {
    var length = 8;
    var converted = _sqlOf(converted: true, mode, r => r.Scope.TenantId!.Length == length).ReplaceLineEndings(" ");

    await Assert.That(converted).DoesNotContain("@>", StringComparison.Ordinal).Because(converted);
    await Assert.That(converted).Contains("length(", StringComparison.Ordinal)
      .Because("the length of the text, as the complex mapping compiled it: " + converted);
    await Assert.That(converted).DoesNotContain("#>>", StringComparison.Ordinal)
      .Because("a string member of the text is not a path into the scope: " + converted);
  }

  /// <summary>
  /// Each containment mode this fixture selects compiles its own query, rather than being served the query another mode
  /// compiled, so each mode's cases assert that mode's SQL.
  /// </summary>
  [Test]
  public async Task EachContainmentMode_CompilesItsOwnQueryAsync() =>
    await ContainmentModeIsolationAssert.EachModeCompilesItsOwnQueryAsync(
      _compilations, mode => _sqlOf(converted: true, mode, r => r.Version == 4141 && r.Data.Name == "isolation-proof"), [ContainmentMode.ExpressionTree, ContainmentMode.TranslatedTree]);
}
