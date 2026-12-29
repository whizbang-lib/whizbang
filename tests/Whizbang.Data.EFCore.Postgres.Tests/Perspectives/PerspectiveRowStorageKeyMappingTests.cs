// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// How Entity Framework Core maps a perspective row's soft-delete key (#3319), on the EF Core line this run targets
/// (net10.0 is EF Core 10, net11.0 is EF Core 11; the class runs on both). The key is a public property, so EF Core's
/// per-member property access, which native AOT needs, can reach it; it is <c>[NotMapped]</c>, so a hand-configured
/// context's model gains no property and its table no column; the generated configuration maps it explicitly as the
/// <c>deleted_id</c> key column, which overrides the convention exclusion.
/// </summary>
/// <remarks>Building a model needs a provider, not a server: no connection is opened.</remarks>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCorePerspectiveConfigurationGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lenses/PerspectiveRow.cs</code-under-test>
[Category("Shard1")]
public class PerspectiveRowStorageKeyMappingTests {
  private const string PROBE = "Host=localhost;Database=probe;Username=u;Password=p";

  private static readonly string[] _handMapped = [
    nameof(PerspectiveRow<>.CreatedAt), nameof(PerspectiveRow<>.Id), nameof(PerspectiveRow<>.Scope),
    nameof(PerspectiveRow<>.UpdatedAt), nameof(PerspectiveRow<>.Version)];

  private static readonly string[] _streamKey = ["Id"];

  private static readonly string[] _lifeKey = ["id", PerspectiveLives.KEY_COLUMN];

  [Test]
  public async Task AHandConfiguredContext_MapsNoKeyProperty_AndItsTableHasNoDeletedIdColumnAsync() {
    await using var context = HandConfigured.Create();
    var row = context.Model.FindEntityType(typeof(PerspectiveRow<HandModel>))!;
    var table = StoreObjectIdentifier.Table("hand_rows", "public");

    await Assert.That(row.FindProperty(PerspectiveLives.KEY_MEMBER)).IsNull()
      .Because("the key is not mapped by convention; a hand-configured context reads tables that have no deleted_id");
    await Assert.That(row.GetProperties().Select(p => p.GetColumnName(table)!).ToList())
      .DoesNotContain(PerspectiveLives.KEY_COLUMN);
    await Assert.That(row.GetProperties().Select(p => p.Name).Order().ToList())
      .IsEquivalentTo(_handMapped)
      .Because("the row's model is exactly what it was before the key became a property");
    await Assert.That(row.FindPrimaryKey()!.Properties.Select(p => p.Name).ToList()).IsEquivalentTo(_streamKey);
  }

  [Test]
  public async Task TheGeneratedConfiguration_MapsTheKeyProperty_AsTheDeletedIdKeyColumnAsync() {
    await using var context = Generated();
    var row = context.Model.FindEntityType(typeof(PerspectiveRow<LivesOrder>))!;
    var table = StoreObjectIdentifier.Table(row.GetTableName()!, row.GetSchema());
    var key = row.FindProperty(PerspectiveLives.KEY_MEMBER);

    await Assert.That(key).IsNotNull().Because("the explicit mapping overrides the [NotMapped] convention exclusion");
    await Assert.That(key!.GetColumnName(table)).IsEqualTo(PerspectiveLives.KEY_COLUMN)
      .Because("the same column as before, so there is no migration and old and new instances read each other's rows");
    await Assert.That(key.ClrType).IsEqualTo(typeof(Guid));
    await Assert.That(key.IsNullable).IsFalse();
    await Assert.That(key.IsShadowProperty()).IsFalse();
    await Assert.That(key.PropertyInfo).IsNotNull().Because("a CLR property, not a field");
    await Assert.That(key.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property)
      .Because("EF Core reaches the key through its property, so the precompiler declares no backtick accessor (dotnet/efcore#40022)");
    await Assert.That(row.FindPrimaryKey()!.Properties.Select(p => p.GetColumnName(table)!).ToList())
      .IsEquivalentTo(_lifeKey);
  }

  [Test]
  public async Task TheGeneratedConfiguration_StillLeavesDeletedIdAndIsDeletedUnmapped_AndMapsDeletedAtAsBeforeAsync() {
    await using var context = Generated();
    var row = context.Model.FindEntityType(typeof(PerspectiveRow<LivesOrder>))!;
    var table = StoreObjectIdentifier.Table(row.GetTableName()!, row.GetSchema());

    await Assert.That(row.FindProperty(nameof(PerspectiveRow<>.DeletedId))).IsNull();
    await Assert.That(row.FindProperty(nameof(PerspectiveRow<>.IsDeleted))).IsNull();
    await Assert.That(row.FindProperty(nameof(PerspectiveRow<>.DeletedAt))!.GetColumnName(table))
      .IsEqualTo(PerspectiveLives.DELETED_AT_COLUMN);
    await Assert.That(row.GetProperties().Count(p => p.GetColumnName(table) == PerspectiveLives.KEY_COLUMN)).IsEqualTo(1)
      .Because("one property holds the record's life");
  }

  private static LivesDbContext Generated() => new(
    new DbContextOptionsBuilder<LivesDbContext>()
      .UseNpgsql(PROBE)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  /// <summary>A consumer's model on a hand-configured context.</summary>
  public sealed class HandModel {
    /// <summary>A member, so the document is not empty.</summary>
    public string Name { get; set; } = string.Empty;
  }

  private sealed class HandConfigured(DbContextOptions<HandConfigured> options) : DbContext(options) {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    public static HandConfigured Create() => new(
      new DbContextOptionsBuilder<HandConfigured>()
        .UseNpgsql(PROBE)
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<HandModel>>(entity => {
        entity.ToTable("hand_rows", "public");
        entity.HasKey(e => e.Id);
        entity.OwnsOne(e => e.Data);
        entity.OwnsOne(e => e.Metadata);
        entity.Property(e => e.Scope).HasConversion(
          v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
          v => JsonSerializer.Deserialize<PerspectiveScope>(v, JsonSerializerOptions.Default)!);
      });
  }
}
