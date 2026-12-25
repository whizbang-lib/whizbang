// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.CompiledModel.Tests;

/// <summary>
/// The model a generated context builds has Entity Framework use the property of every member of the generic row and of
/// every collection with a setter in the document, and the backing field of everything else, as it always did (#3176).
/// </summary>
/// <remarks>
/// These are the members EF Core's query precompiler cannot reach through a backing field: a member of a generic entity
/// type gets an accessor with a backtick in its name, which does not compile (dotnet/efcore#40022), and a
/// <c>List&lt;T&gt;</c> gets a by-value field accessor that throws when first read (dotnet/efcore#40023). Measured in a
/// native publish: with these members on their properties the generic row is read, filtered, projected and updated by
/// precompiled queries; without, the interceptors do not compile.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
public class PerspectivePropertyAccessTests {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=property-access;Username=u;Password=p";

  private static CompiledModelDbContext _newContext() =>
    new(new DbContextOptionsBuilder<CompiledModelDbContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private static IEntityType _row(DbContext context) =>
    context.Model.FindEntityType(typeof(PerspectiveRow<ManifestView>))!;

  private static IReadOnlyComplexProperty _complex(IReadOnlyTypeBase type, string name) => type.FindComplexProperty(name)!;

  [Test]
  public async Task EveryMemberOfTheRow_UsesItsPropertyAsync() {
    await using var context = _newContext();
    var row = _row(context);

    foreach (var name in new[] { "Id", "CreatedAt", "UpdatedAt", "Version", "DeletedAt" }) {
      await Assert.That(row.FindProperty(name)!.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property)
        .Because($"{name} is a member of the generic row");
    }
    foreach (var name in new[] { "Data", "Metadata", "Scope" }) {
      await Assert.That(_complex(row, name).GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property)
        .Because($"{name} is a member of the generic row");
    }
  }

  [Test]
  public async Task EveryCollectionWithASetter_UsesItsProperty_AtAnyDepthAsync() {
    await using var context = _newContext();
    var data = _complex(_row(context), "Data").ComplexType;
    var scope = _complex(_row(context), "Scope").ComplexType;

    await Assert.That(data.FindProperty("Tags")!.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
    await Assert.That(_complex(data, "Ship").ComplexType.FindProperty("Lines")!.GetPropertyAccessMode())
      .IsEqualTo(PropertyAccessMode.Property);
    var items = _complex(data, "Items");
    await Assert.That(items.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
    await Assert.That(items.ComplexType.FindProperty("Notes")!.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
    await Assert.That(scope.FindProperty("AllowedPrincipals")!.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
    await Assert.That(_complex(scope, "Extensions").GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
  }

  [Test]
  public async Task EverythingElse_KeepsEntityFrameworksDefaultAsync() {
    await using var context = _newContext();
    var data = _complex(_row(context), "Data").ComplexType;

    await Assert.That(context.GetService<IDesignTimeModel>().Model.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.PreferField)
      .Because("nothing is set model-wide: an init member on property access is assigned in code that does not compile");
    await Assert.That(data.FindProperty("Frozen")!.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.PreferField)
      .Because("an init-only collection cannot be assigned outside an initializer; WHIZ206 asks for a setter instead");
    await Assert.That(data.FindProperty("Title")!.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.PreferField);
    await Assert.That(_complex(data, "Items").ComplexType.FindProperty("Sku")!.GetPropertyAccessMode())
      .IsEqualTo(PropertyAccessMode.PreferField);
  }

  [Test]
  public async Task APathTheModelDoesNotMap_IsPassedOverAsync() {
    await using var context = new UnmappedPathContext(new DbContextOptionsBuilder<UnmappedPathContext>()
      .UseNpgsql(UNUSED_CONNECTION)
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    var data = context.Model.FindEntityType(typeof(PerspectiveRow<ManifestView>))!.FindComplexProperty("Data")!.ComplexType;

    await Assert.That(data.FindProperty("Tags")).IsNull()
      .Because("an ignored member has no accessor, so there is nothing to mask");
    await Assert.That(data.FindComplexProperty("Ship")!.ComplexType.FindProperty("Lines")!.GetPropertyAccessMode())
      .IsEqualTo(PropertyAccessMode.Property)
      .Because("the paths the model does not map are passed over, and the rest still apply");
  }

  /// <summary>A hand-configured context whose document leaves a member out, naming paths it does not map.</summary>
  [Test]
  public async Task TheSoftDeleteKey_IsAPropertyOfTheRow_ReachedThroughItsAccessor_AsTheDeletedIdColumnAsync() {
    // #3319: the key was a private field, which a member access mode cannot mask, so a native publish failed on it.
    await using var context = _newContext();
    var key = _row(context).FindProperty(Whizbang.Core.Perspectives.PerspectiveLives.KEY_MEMBER)!;

    await Assert.That(key.PropertyInfo).IsNotNull().Because("a CLR property, which the precompiler reaches without a field accessor");
    await Assert.That(key.GetPropertyAccessMode()).IsEqualTo(PropertyAccessMode.Property);
    await Assert.That(key.GetColumnName()).IsEqualTo(Whizbang.Core.Perspectives.PerspectiveLives.KEY_COLUMN);
  }

  private sealed class UnmappedPathContext(DbContextOptions<UnmappedPathContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<ManifestView>>(entity => {
        entity.ToTable("manifests");
        entity.HasKey(e => e.Id);
        entity.Ignore(e => e.Metadata);
        entity.Ignore(e => e.Scope);
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.Ignore(m => m.Tags);
          PerspectivePropertyAccess.UseProperties(d, "Tags", "Missing.Lines", "Title.Length", "Ship.Lines");
        });
      });
  }
}
