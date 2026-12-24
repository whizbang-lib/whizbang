// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>The model of the scope mapping fixture.</summary>
public class ScopeMappingModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>
/// A perspective row's scope is mapped as one converted value on a line that cannot read a JSON complex collection
/// natively (dotnet/efcore#40026, #3297), and as the complex property it was on a line that can.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveScopeMapping.cs</code-under-test>
[Category("Shard1")]
public class PerspectiveScopeMappingTests {
  /// <summary>A line whose answer the test chooses.</summary>
  private sealed class StubLine(bool readsNatively) : IEntityFrameworkCoreLine {
    public Version ValidatedEfCoreMinimum => new(0, 0);
    public Version ValidatedEfCoreExclusiveMaximum => new(0, 0);
    public Version ValidatedNpgsqlMinimum => new(0, 0);
    public Version ValidatedNpgsqlExclusiveMaximum => new(0, 0);
    public bool ReadsJsonComplexCollectionsNatively => readsNatively;
  }

  private sealed class MappingContext(DbContextOptions<MappingContext> options, IEntityFrameworkCoreLine? line) : DbContext(options) {
    public IEntityFrameworkCoreLine? Line { get; } = line;

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<ScopeMappingModel>>(entity => {
        entity.ToTable("wh_per_scope_mapping");
        entity.HasKey(e => e.Id);
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        if (Line is null) {
          PerspectiveScopeMapping.Map(entity);
        } else {
          PerspectiveScopeMapping.Map(entity, Line);
        }
      });
  }

  private sealed class LineCacheKeyFactory : IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) =>
      (context.GetType(), ((MappingContext)context).Line?.ReadsJsonComplexCollectionsNatively, designTime);
  }

  private static IEntityType _rowOf(IEntityFrameworkCoreLine? line) {
    var options = new DbContextOptionsBuilder<MappingContext>()
      .UseNpgsql("Host=localhost;Database=unused")
      .ReplaceService<IModelCacheKeyFactory, LineCacheKeyFactory>()
      .Options;
    using var context = new MappingContext(options, line);
    return context.Model.FindEntityType(typeof(PerspectiveRow<ScopeMappingModel>))!;
  }

  /// <summary>On a line that cannot read complex collections natively, the scope is one converted jsonb value.</summary>
  [Test]
  public async Task Map_OnALineWithoutNativeComplexCollections_MapsTheScopeAsOneConvertedValueAsync() {
    var row = _rowOf(new StubLine(readsNatively: false));

    var scope = row.FindProperty(nameof(PerspectiveRow<>.Scope));
    await Assert.That(row.FindComplexProperty(nameof(PerspectiveRow<>.Scope))).IsNull();
    await Assert.That(scope).IsNotNull();
    await Assert.That(scope!.GetColumnName()).IsEqualTo("scope");
    await Assert.That(scope.GetColumnType()).IsEqualTo("jsonb");
    await Assert.That(scope.GetValueConverter()).IsNotNull();
    var snapshot = (PerspectiveScope)scope.GetValueComparer().Snapshot(new PerspectiveScope { TenantId = "tenant-a" })!;
    await Assert.That(snapshot.TenantId).IsEqualTo("tenant-a");
    await Assert.That(scope.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
  }

  /// <summary>On a line that can, the scope is the complex property it was, its extensions a complex collection.</summary>
  [Test]
  public async Task Map_OnALineWithNativeComplexCollections_MapsTheScopeAsAComplexPropertyAsync() {
    var row = _rowOf(new StubLine(readsNatively: true));

    var scope = row.FindComplexProperty(nameof(PerspectiveRow<>.Scope));
    await Assert.That(row.FindProperty(nameof(PerspectiveRow<>.Scope))).IsNull();
    await Assert.That(scope).IsNotNull();
    await Assert.That(scope!.ComplexType.GetContainerColumnName()).IsEqualTo("scope");
    var extensions = scope.ComplexType.FindComplexProperty(nameof(PerspectiveScope.Extensions));
    await Assert.That(extensions!.IsCollection).IsTrue();
    await Assert.That(extensions.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
    await Assert.That(scope.ComplexType.FindProperty(nameof(PerspectiveScope.AllowedPrincipals))!.GetPropertyAccessMode())
      .IsEqualTo(PropertyAccessMode.Property);
  }

  /// <summary>The overload the generated configuration calls maps for the line the build runs against.</summary>
  [Test]
  public async Task Map_ForTheCurrentLine_FollowsThatLinesAnswerAsync() {
    var row = _rowOf(line: null);

    var converted = row.FindProperty(nameof(PerspectiveRow<>.Scope)) is not null;
    await Assert.That(converted).IsEqualTo(!EntityFrameworkCoreLine.Current.ReadsJsonComplexCollectionsNatively);
  }
}
