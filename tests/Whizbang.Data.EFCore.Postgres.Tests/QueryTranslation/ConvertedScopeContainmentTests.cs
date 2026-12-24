// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
        PerspectiveScopeMapping.Map(entity, new Line(readsNatively: !Converted));
      });
      modelBuilder.UseWhizbangJsonbContainment();
    }
  }

  private sealed class Line(bool readsNatively) : global::Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines.IEntityFrameworkCoreLine {
    public Version ValidatedEfCoreMinimum => new(0, 0);
    public Version ValidatedEfCoreExclusiveMaximum => new(0, 0);
    public Version ValidatedNpgsqlMinimum => new(0, 0);
    public Version ValidatedNpgsqlExclusiveMaximum => new(0, 0);
    public bool ReadsJsonComplexCollectionsNatively => readsNatively;
  }

  private sealed class ModelPerMapping : IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) =>
      (context.GetType(), ((ContainmentContext)context).Converted, designTime);
  }

  private static DbContextOptions<ContainmentContext> _options(bool reshape) {
    var builder = new DbContextOptionsBuilder<ContainmentContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ReplaceService<IModelCacheKeyFactory, ModelPerMapping>()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    if (reshape) {
      builder.UseWhizbangContainmentReshape();
    }
    return builder.Options;
  }

  // Built once per mechanism: a fresh options instance per case would ask for a new internal service provider each time.
  private static readonly DbContextOptions<ContainmentContext> _markers = _options(reshape: false);
  private static readonly DbContextOptions<ContainmentContext> _reshape = _options(reshape: true);

  [After(Test)]
  public void RestoreTheContainmentMode() => JsonbContainmentSwitch.Reset();

  private static string _sql(bool converted, ContainmentMode mode, string? tenant) {
    JsonbContainmentSwitch.SetMode(mode);
    using var context = new ContainmentContext(mode == ContainmentMode.TranslatedTree ? _reshape : _markers, converted);
    return context.Set<PerspectiveRow<ScopeContainmentModel>>().Where(r => r.Scope.TenantId == tenant).ToQueryString();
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
}
