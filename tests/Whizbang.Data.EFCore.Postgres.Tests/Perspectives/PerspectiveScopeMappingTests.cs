// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>The model of the scope mapping fixture.</summary>
public class ScopeMappingModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>
/// A perspective row's scope is one converted jsonb value, on every build and EF Core line (dotnet/efcore#40026, #3297):
/// one storage and query shape whether or not a service is published native AOT.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveScopeMapping.cs</code-under-test>
[Category("Shard1")]
public class PerspectiveScopeMappingTests {
  private sealed class MappingContext(DbContextOptions<MappingContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<ScopeMappingModel>>(entity => {
        entity.ToTable("wh_per_scope_mapping");
        entity.HasKey(e => e.Id);
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        PerspectiveScopeMapping.Map(entity);
      });
  }

  private static IEntityType _row() {
    var options = new DbContextOptionsBuilder<MappingContext>().UseNpgsql("Host=localhost;Database=unused").Options;
    using var context = new MappingContext(options);
    return context.Model.FindEntityType(typeof(PerspectiveRow<ScopeMappingModel>))!;
  }

  /// <summary>The scope is one jsonb column read through the scope's converter and compared by its document.</summary>
  [Test]
  public async Task Map_MapsTheScopeAsOneConvertedValueAsync() {
    var row = _row();

    var scope = row.FindProperty(nameof(PerspectiveRow<>.Scope));
    await Assert.That(row.FindComplexProperty(nameof(PerspectiveRow<>.Scope))).IsNull()
      .Because("a complex scope holds a complex collection, which a native AOT read cannot materialize");
    await Assert.That(scope).IsNotNull();
    await Assert.That(scope!.GetColumnName()).IsEqualTo("scope");
    await Assert.That(scope.GetColumnType()).IsEqualTo("jsonb");
    await Assert.That(scope.GetValueConverter()).IsNotNull();
    var snapshot = (PerspectiveScope)scope.GetValueComparer().Snapshot(new PerspectiveScope { TenantId = "tenant-a" })!;
    await Assert.That(snapshot.TenantId).IsEqualTo("tenant-a");
    await Assert.That(scope.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
  }
}
