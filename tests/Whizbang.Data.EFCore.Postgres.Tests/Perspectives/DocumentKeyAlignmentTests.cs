// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// What the document options of a context's model are: the persistence profile's own when both writers agree, the
/// serializer aligned with Entity Framework's keys when they do not (the default), and refused when the model opts out
/// with <see cref="DocumentKeyAlignment.Refuse"/> (#3139).
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/DocumentKeyAgreement.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/DocumentKeyAlignment.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class DocumentKeyAlignmentTests {
  private static KeyModel _document() => new() {
    Title = "t",
    Note = "n",
    Inner = new KeyInner { City = "Springfield", Town = new KeyTown { Name = "Shelbyville" } },
    Address = new KeyAddress { Street = "Main" },
    Lines = [new KeyLine { Sku = "a", Package = new KeyAddress { Street = "Dock" } }],
  };

  private static void _aligned(ModelBuilder modelBuilder) {
    DocumentKeyFixtures.Renamed(modelBuilder);
    modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
  }

  private static void _refusing(ModelBuilder modelBuilder) {
    DocumentKeyFixtures.Renamed(modelBuilder);
    modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.Refuse);
  }

  /// <summary>The fixture document as the aligned options write it: every key the model's.</summary>
  private const string ALIGNED_JSON =
    """{"Title":"t","nt":"n","inr":{"cty":"Springfield","twn":{"Name":"Shelbyville"}},"Address":{"Street":"Main"},"lns":[{"Sku":"a","Package":{"Street":"Dock"}}]}""";

  [Test]
  public async Task AModelWhoseWritersAgree_IsWrittenWithTheDocumentOptionsThemselvesAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Agreed);

    await Assert.That(DocumentKeyAgreement.DocumentOptionsFor(model)).IsSameReferenceAs(PerspectiveDocumentSerialization.Options);
  }

  [Test]
  public async Task AModelWhoseWritersDisagree_IsAligned_ByDefaultAsync() {
    var options = DocumentKeyAgreement.DocumentOptionsFor(DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed));

    var json = JsonSerializer.Serialize(_document(), options.GetTypeInfo(typeof(KeyModel)));

    await Assert.That(json).IsEqualTo(ALIGNED_JSON)
      .Because("a model that sets nothing has the atomic upsert write Entity Framework's keys");
  }

  [Test]
  public async Task AModelThatOptsOut_IsRefused_NamingEveryMemberWhoseKeysDifferAsync() {
    var model = DocumentKeyFixtures.Model(_refusing);

    var refused = await Assert.That(() => DocumentKeyAgreement.DocumentOptionsFor(model)).Throws<DocumentKeyMismatchException>();

    await Assert.That(refused!.Mismatches.Select(m => m.MemberPath).ToList())
      .IsEquivalentTo(["Address", "Inner", "Inner.City", "Inner.Town", "Lines", "Lines.Package"]);
  }

  [Test]
  public async Task TheSetting_DefaultsToAlignWithModel_AndIsReadBackFromTheModelAsync() {
    await Assert.That(DocumentKeyAlignmentModelExtensions.AlignmentOf(DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed)))
      .IsEqualTo(DocumentKeyAlignment.AlignWithModel);
    await Assert.That(DocumentKeyAlignmentModelExtensions.AlignmentOf(DocumentKeyFixtures.Model(_aligned)))
      .IsEqualTo(DocumentKeyAlignment.AlignWithModel);
    await Assert.That(DocumentKeyAlignmentModelExtensions.AlignmentOf(DocumentKeyFixtures.Model(b => {
      DocumentKeyFixtures.Renamed(b);
      b.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.Refuse);
    }))).IsEqualTo(DocumentKeyAlignment.Refuse);
  }

  [Test]
  public async Task AnAlignedModel_IsWrittenUnderEntityFrameworksKeysAtEveryLevelAsync() {
    var options = DocumentKeyAgreement.DocumentOptionsFor(DocumentKeyFixtures.Model(_aligned));

    var json = JsonSerializer.Serialize(_document(), options.GetTypeInfo(typeof(KeyModel)));

    await Assert.That(json).IsEqualTo(ALIGNED_JSON);
  }

  [Test]
  public async Task AlignmentLeavesThePersistenceProfileItself_AsItWasAsync() {
    _ = DocumentKeyAgreement.DocumentOptionsFor(DocumentKeyFixtures.Model(_aligned));

    var json = JsonSerializer.Serialize(_document(), PerspectiveDocumentSerialization.Options.GetTypeInfo(typeof(KeyModel)));

    await Assert.That(json).IsEqualTo(
      """{"Title":"t","nt":"n","Inner":{"City":"Springfield","Town":{"Name":"Shelbyville"}},"adr":{"Street":"Main"},"Lines":[{"Sku":"a","pkg":{"Street":"Dock"}}]}""")
      .Because("the aligned options are the model's own; every other document is written as before");
  }

  [Test]
  public async Task AnAlignedModelsOptions_AreBuiltOnce_AndReadBackTheirOwnDocumentAsync() {
    var model = DocumentKeyFixtures.Model(_aligned);
    var options = DocumentKeyAgreement.DocumentOptionsFor(model);

    await Assert.That(DocumentKeyAgreement.DocumentOptionsFor(model)).IsSameReferenceAs(options);
    var json = JsonSerializer.Serialize(_document(), options.GetTypeInfo(typeof(KeyModel)));
    var read = (KeyModel)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(KeyModel)))!;
    await Assert.That(read.Inner.Town.Name).IsEqualTo("Shelbyville");
    await Assert.That(read.Lines[0].Package.Street).IsEqualTo("Dock");
  }

  [Test]
  public async Task AMemberEntityFrameworkNamesTwoWays_CannotBeAligned_AndIsRefusedAsync() {
    // KeyAddress.Street is "st" under Address and "Street" under each line's Package: one serializer contract per type
    // cannot write both.
    var model = DocumentKeyFixtures.Model(b => {
      b.Entity<PerspectiveRow<KeyModel>>(entity => {
        DocumentKeyFixtures.System(entity, DocumentKeyFixtures.TABLE);
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexProperty(p => p.Address, a => a.Property(p => p.Street).HasJsonPropertyName("st"));
        });
      });
      b.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    });

    var refused = await Assert.That(() => DocumentKeyAgreement.DocumentOptionsFor(model)).Throws<DocumentKeyMismatchException>();

    await Assert.That(refused!.Message).Contains("cannot be aligned", StringComparison.Ordinal);
    await Assert.That(refused.Mismatches.Select(m => $"{m.MemberPath}={m.ModelKey}").ToList())
      .IsEquivalentTo(["Address.Street=st", "Lines.Package.Street=Street"]);
  }

  [Test]
  public async Task TwoMembersAlignedOntoOneKey_CannotBeAligned_AndIsRefusedAsync() {
    // Title renamed to the key the serializer already writes Note under: the aligned type would hold "nt" twice.
    var model = DocumentKeyFixtures.Model(b => {
      b.Entity<PerspectiveRow<KeyAgreedModel>>(entity => {
        DocumentKeyFixtures.System(entity, DocumentKeyFixtures.AGREED_TABLE);
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.Property(p => p.Note).HasJsonPropertyName("Address");
          d.ComplexProperty(p => p.Address, a => a.HasJsonPropertyName("nt"));
        });
      });
      b.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    });

    await Assert.That(DocumentKeyAgreement.DocumentOptionsFor(model).GetTypeInfo(typeof(KeyAgreedModel)).Properties
      .Select(p => p.Name).ToList()).IsEquivalentTo(["Address", "nt"])
      .Because("a swap is not a collision: each member lands on the key the other left");
  }

  [Test]
  public async Task AMemberAlignedOntoAKeyAnotherMemberHolds_CannotBeAligned_AndIsRefusedAsync() {
    // Note is renamed to "Address", the key Address keeps: one aligned contract would hold "Address" twice.
    var model = DocumentKeyFixtures.Model(b => b.Entity<PerspectiveRow<KeyAgreedModel>>(entity => {
      DocumentKeyFixtures.System(entity, DocumentKeyFixtures.AGREED_TABLE);
      entity.ComplexProperty(e => e.Data, d => {
        d.ToJson("data");
        d.Property(p => p.Note).HasJsonPropertyName("Address");
      });
    }));

    var refused = await Assert.That(() => DocumentKeyAgreement.DocumentOptionsFor(model)).Throws<DocumentKeyMismatchException>();

    await Assert.That(refused!.Message).Contains("cannot be aligned", StringComparison.Ordinal);
    await Assert.That(refused.Mismatches.Select(m => $"{m.MemberPath}={m.ModelKey}").ToList()).IsEquivalentTo(["Note=Address"]);
  }

  [Test]
  [NotInParallel("JsonContextRegistry")] // registers a resolver in the process-wide JsonContextRegistry, which rebuilds the persistence profile
  public async Task AModelsOptions_AreRebuiltWhenThePersistenceProfileIs_SoALateRegistrationIsSeenAsync() {
    var model = DocumentKeyFixtures.Model(_aligned);
    var before = DocumentKeyAgreement.DocumentOptionsFor(model);

    // An assembly registering its contexts late moves the registry's generation, and the profile is rebuilt.
    Whizbang.Core.Serialization.JsonContextRegistry.RegisterContext(
      System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(), priority: int.MinValue,
      profile: Whizbang.Core.Serialization.SerializationProfile.Persistence);
    var after = DocumentKeyAgreement.DocumentOptionsFor(model);

    await Assert.That(after).IsNotSameReferenceAs(before);
    await Assert.That(DocumentKeyAgreement.DocumentOptionsFor(model)).IsSameReferenceAs(after);
    await Assert.That(after.GetTypeInfo(typeof(KeyModel)).Properties.Select(p => p.Name).ToList())
      .IsEquivalentTo(["Title", "nt", "inr", "Address", "lns"]);
  }

  // The startup check, and the [JsonPropertyName] convention, ride the options extension every generated context carries.
  private sealed class RefusingContext(DbContextOptions<RefusingContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => _refusing(modelBuilder);
  }

  private sealed class AligningContext(DbContextOptions<AligningContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => _aligned(modelBuilder);
  }

  private sealed class DefaultContext(DbContextOptions<DefaultContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => DocumentKeyFixtures.Renamed(modelBuilder);
  }

  // Only the document's root and the scope's root are configured: every nested name is left to the conventions.
  private sealed class AttributeContext(DbContextOptions<AttributeContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<KeyModel>>(entity => {
        DocumentKeyFixtures.System(entity, DocumentKeyFixtures.TABLE, scopeKey: false);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
      });
  }

  private sealed class FieldContext(DbContextOptions<FieldContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<KeyFieldModel>>(entity => {
        DocumentKeyFixtures.System(entity, "wh_per_key_field", scopeKey: false);
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexProperty<KeyAddress>(nameof(KeyFieldModel.Box));
        });
      });
  }

  private sealed class ExplicitRenameContext(DbContextOptions<ExplicitRenameContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<KeyModel>>(entity => {
        DocumentKeyFixtures.System(entity, DocumentKeyFixtures.TABLE, scopeKey: false);
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexProperty(p => p.Address, a => a.HasJsonPropertyName("where"));
          d.ComplexCollection(p => p.Lines, l => l.ComplexProperty(p => p.Package, k => k.HasJsonPropertyName("box")));
        });
      });
  }

  private static DbContextOptions<TContext> _options<TContext>() where TContext : DbContext =>
    new DbContextOptionsBuilder<TContext>()
      .UseNpgsql("Host=localhost;Database=probe;Username=u;Password=p", npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  [Test]
  public async Task AContextThatOptsOut_AndWhoseWritersDisagree_FailsWhenItsModelIsBuiltAsync() {
    await using var context = new RefusingContext(_options<RefusingContext>());

    var refused = await Assert.That(() => context.Model).Throws<DocumentKeyMismatchException>();

    await Assert.That(refused!.Message).Contains("Inner.Town (on KeyInner) is 'twn' to Entity Framework and 'Town' to the serializer",
      StringComparison.Ordinal);
  }

  [Test]
  public async Task AContextThatOptsIntoAlignment_BuildsItsModelAsync() {
    await using var context = new AligningContext(_options<AligningContext>());

    await Assert.That(context.Model.FindEntityType(typeof(PerspectiveRow<KeyModel>))).IsNotNull();
  }

  [Test]
  public async Task AContextLeftAtTheDefault_BuildsItsModel_AndWritesEntityFrameworksKeysAsync() {
    await using var context = new DefaultContext(_options<DefaultContext>());

    var json = JsonSerializer.Serialize(_document(), DocumentKeyAgreement.DocumentOptionsFor(context.Model).GetTypeInfo(typeof(KeyModel)));

    // The options extension's convention gives the attribute-renamed nested objects the attribute's key (adr, pkg), so
    // only the fluent renames are aligned.
    await Assert.That(json).IsEqualTo(
      """{"Title":"t","nt":"n","inr":{"cty":"Springfield","twn":{"Name":"Shelbyville"}},"adr":{"Street":"Main"},"lns":[{"Sku":"a","pkg":{"Street":"Dock"}}]}""");
  }

  [Test]
  public async Task ANestedObjectOrCollectionRenamedByAttribute_IsStoredUnderTheAttributesKey_ByConventionAsync() {
    // Entity Framework has no [JsonPropertyName] convention for a complex property; the one the options extension adds
    // gives a nested object, an object inside a collection element and the scope's extensions the serializer's key.
    await using var context = new AttributeContext(_options<AttributeContext>());
    var row = context.Model.FindEntityType(typeof(PerspectiveRow<KeyModel>))!;
    var data = row.FindComplexProperty(nameof(PerspectiveRow<>.Data))!.ComplexType;
    var scope = row.FindComplexProperty(nameof(PerspectiveRow<>.Scope))!.ComplexType;

    await Assert.That(data.FindComplexProperty(nameof(KeyModel.Address))!.GetJsonPropertyName()).IsEqualTo("adr");
    await Assert.That(data.FindComplexProperty(nameof(KeyModel.Lines))!.ComplexType
      .FindComplexProperty(nameof(KeyLine.Package))!.GetJsonPropertyName()).IsEqualTo("pkg");
    await Assert.That(scope.FindComplexProperty(nameof(PerspectiveScope.Extensions))!.GetJsonPropertyName()).IsEqualTo("ex")
      .Because("a context that maps the scope with ToJson(\"scope\") alone reads its extensions where the serializer wrote them");
    await Assert.That(DocumentKeyAgreement.MismatchesOf(context.Model, PerspectiveDocumentSerialization.Options)).IsEmpty();
    await Assert.That(DocumentKeyAgreement.DocumentOptionsFor(context.Model)).IsSameReferenceAs(PerspectiveDocumentSerialization.Options)
      .Because("with the attribute honored by both writers there is nothing to align");
  }

  [Test]
  public async Task AnExplicitRename_WinsOverTheAttributeAsync() {
    await using var context = new ExplicitRenameContext(_options<ExplicitRenameContext>());
    var data = context.Model.FindEntityType(typeof(PerspectiveRow<KeyModel>))!
      .FindComplexProperty(nameof(PerspectiveRow<>.Data))!.ComplexType;

    await Assert.That(data.FindComplexProperty(nameof(KeyModel.Address))!.GetJsonPropertyName()).IsEqualTo("where");
    await Assert.That(data.FindComplexProperty(nameof(KeyModel.Lines))!.ComplexType
      .FindComplexProperty(nameof(KeyLine.Package))!.GetJsonPropertyName()).IsEqualTo("box");
  }

  [Test]
  public async Task ANestedObjectMappedFromAField_KeepsItsOwnName_TheSerializerDoesNotWriteFieldsAsync() {
    await using var context = new FieldContext(_options<FieldContext>());
    var box = context.Model.FindEntityType(typeof(PerspectiveRow<KeyFieldModel>))!
      .FindComplexProperty(nameof(PerspectiveRow<>.Data))!.ComplexType
      .FindComplexProperty(nameof(KeyFieldModel.Box))!;

    await Assert.That(box.FieldInfo).IsNotNull();
    await Assert.That(box.GetJsonPropertyName()).IsEqualTo(nameof(KeyFieldModel.Box))
      .Because("the convention reads a property's attribute; a field has one writer, Entity Framework, and keeps its name");
  }
}
