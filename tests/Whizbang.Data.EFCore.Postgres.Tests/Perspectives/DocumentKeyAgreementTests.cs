// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Which members of a perspective document Entity Framework and the atomic upsert's serializer name differently
/// (#3139).
/// </summary>
/// <remarks>
/// <para>
/// Entity Framework reads, queries and writes a document under the names its model holds: <c>HasJsonPropertyName</c>,
/// and <c>[JsonPropertyName]</c> on a scalar, but not on a nested object or collection (it has no attribute convention
/// for a complex property). The atomic upsert serializes the model, which honors <c>[JsonPropertyName]</c> everywhere
/// and never sees a fluent rename. Each difference is a key one writer stores and the other never finds.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/DocumentKeyAgreement.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class DocumentKeyAgreementTests {
  private static string _lines(IEnumerable<DocumentKeyMismatch> mismatches) =>
    string.Join(" | ", mismatches.Select(m => $"{m.Column}:{m.MemberPath} model={m.ModelKey} serializer={m.SerializerKey}"));

  [Test]
  public async Task EveryRenameOneWriterSeesAndTheOtherDoesNot_IsAMismatch_AtEveryLevelAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);

    var mismatches = DocumentKeyAgreement.MismatchesOf(model, DocumentKeyFixtures.WithProviders());

    await Assert.That(_lines(mismatches)).IsEqualTo(string.Join(" | ",
      "data:Address model=Address serializer=adr",
      "data:Inner model=inr serializer=Inner",
      "data:Inner.City model=cty serializer=City",
      "data:Inner.Town model=twn serializer=Town",
      "data:Lines model=lns serializer=Lines",
      "data:Lines.Package model=Package serializer=pkg"))
      .Because("a fluent rename is the model's alone, an attribute on a nested object the serializer's alone; an "
        + "attribute on a scalar (Note as nt) is honored by both and is not reported");
  }

  [Test]
  public async Task MetadataThatCannotNameItsMember_IsMatchedByTheMembersDeclaredNameAsync() {
    // The framework's generated contexts build their metadata without attribute providers.
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);

    var mismatches = DocumentKeyAgreement.MismatchesOf(model, DocumentKeyFixtures.WithoutProviders());

    await Assert.That(_lines(mismatches))
      .IsEqualTo(_lines(DocumentKeyAgreement.MismatchesOf(model, DocumentKeyFixtures.WithProviders())));
  }

  [Test]
  public async Task AMismatch_CarriesTheRowTheDeclaringTypeAndTheModelKeysOfItsParentsAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);

    var mismatches = DocumentKeyAgreement.MismatchesOf(model, DocumentKeyFixtures.WithProviders());

    var town = mismatches.Single(m => m.MemberPath == "Inner.Town");
    await Assert.That(town.RowType).IsEqualTo(typeof(PerspectiveRow<KeyModel>));
    await Assert.That(town.DeclaringType).IsEqualTo(typeof(KeyInner));
    await Assert.That(string.Join("/", town.ModelParentPath)).IsEqualTo("inr");
    var package = mismatches.Single(m => m.MemberPath == "Lines.Package");
    await Assert.That(string.Join("/", package.ModelParentPath)).IsEqualTo("lns/[]")
      .Because("an element of a collection is every element, under the collection's model key");
  }

  // Every walk today visits JSON-mapped types, where Entity Framework always returns a name (the member's own when
  // nothing renames it), so the fallback to the member's name is the contract for a member outside any JSON document and
  // is asserted here directly, through the helper, rather than through a walk that never reaches it.
  [Test]
  public async Task ModelKeyOf_AMemberOutsideAnyJsonDocument_IsItsOwnNameAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Agreed);
    var id = model.FindEntityType(typeof(PerspectiveRow<KeyAgreedModel>))!.FindProperty(nameof(PerspectiveRow<>.Id))!;

    await Assert.That(id.GetJsonPropertyName()).IsNull().Because("a column, not a JSON member, has no JSON name");
    await Assert.That(DocumentKeyAgreement.ModelKeyOf(id)).IsEqualTo(nameof(PerspectiveRow<>.Id));
  }

  [Test]
  public async Task ModelKeyOf_AMemberRenamedInItsDocument_IsTheModelsKeyAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);
    var inner = model.FindEntityType(typeof(PerspectiveRow<KeyModel>))!
      .FindComplexProperty(nameof(PerspectiveRow<>.Data))!.ComplexType.FindComplexProperty(nameof(KeyModel.Inner))!;

    await Assert.That(DocumentKeyAgreement.ModelKeyOf(inner)).IsEqualTo("inr");
  }

  [Test]
  public async Task AMismatch_OfARowTypeThatIsNotGeneric_IsNamedByTheTypeAsync() {
    var mismatch = new DocumentKeyMismatch(typeof(KeyModel), "data", "Inner", typeof(KeyInner), [], "inr", "Inner");

    await Assert.That(mismatch.ToString())
      .IsEqualTo("KeyModel, column data: Inner (on KeyInner) is 'inr' to Entity Framework and 'Inner' to the serializer");
  }

  [Test]
  public async Task ADocumentThatIsACollection_NamesEveryElementAsTheParentOfItsMembersAsync() {
    // A perspective whose model is itself a list stores the document as a JSON array: a member of its elements is under
    // every element, so its parent path starts with the element marker.
    var model = DocumentKeyFixtures.Model(b => b.Entity<PerspectiveRow<List<KeyLine>>>(entity => {
      DocumentKeyFixtures.System(entity, "wh_per_key_lines");
      entity.ComplexCollection(e => e.Data, d => {
        d.ToJson("data");
        d.Property(p => p.Sku).HasJsonPropertyName("sk");
      });
    }));

    var sku = DocumentKeyAgreement.MismatchesOf(model, DocumentKeyFixtures.WithProviders()).Single(m => m.MemberPath == "Sku");

    await Assert.That(sku.ModelKey).IsEqualTo("sk");
    await Assert.That(string.Join("/", sku.ModelParentPath)).IsEqualTo(TemporalPath.COLLECTION);
  }

  [Test]
  public async Task AModelWhoseWritersAgree_AndTheFrameworkScopeConfiguredAsGenerated_HaveNoMismatchAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Agreed);

    await Assert.That(DocumentKeyAgreement.MismatchesOf(model, DocumentKeyFixtures.WithProviders())).IsEmpty();
  }

  [Test]
  public async Task TheFrameworkScopeMappedWithoutItsExtensionsKey_IsAMismatchAsync() {
    // The scope's extensions are [JsonPropertyName("ex")], which a complex collection does not honor: a context that
    // maps the scope without configuring the key reads them under their C# name.
    var model = DocumentKeyFixtures.Model(b => b.Entity<PerspectiveRow<KeyAgreedModel>>(entity => {
      DocumentKeyFixtures.System(entity, DocumentKeyFixtures.AGREED_TABLE, scopeKey: false);
      entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
    }));

    var mismatches = DocumentKeyAgreement.MismatchesOf(model, Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveDocumentSerialization.Options);

    await Assert.That(_lines(mismatches)).IsEqualTo("scope:Extensions model=Extensions serializer=ex");
  }

  [Test]
  public async Task ATypeTheSerializerCannotDescribe_IsNotJudgedAsync() {
    // Nothing describes the fixture's models here, so the atomic upsert would decline them and Entity Framework writes.
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);
    var empty = new JsonSerializerOptions {
      TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(),
    };

    await Assert.That(DocumentKeyAgreement.MismatchesOf(model, empty)).IsEmpty();
  }

  [Test]
  public async Task TheMessage_NamesTheTypeTheMemberPathAndBothKeys_AndTheWayOutAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);
    var mismatches = DocumentKeyAgreement.MismatchesOf(model, DocumentKeyFixtures.WithProviders());

    var exception = new DocumentKeyMismatchException(mismatches);

    await Assert.That(exception).IsAssignableTo<InvalidOperationException>();
    await Assert.That(exception.Mismatches).Count().IsEqualTo(6);
    await Assert.That(exception.Message).Contains(
      "PerspectiveRow<KeyModel>, column data: Inner.Town (on KeyInner) is 'twn' to Entity Framework and 'Town' to the serializer",
      StringComparison.Ordinal);
    await Assert.That(exception.Message).Contains("DocumentKeyAlignment.Refuse", StringComparison.Ordinal)
      .Because("a model is refused only when it opts out of alignment, so the way out is to stop opting out");
    await Assert.That(exception.Message).Contains("HasJsonPropertyName", StringComparison.Ordinal);
  }

  [Test]
  public async Task ANestedTypeTheSerializerDescribesAsAValue_OrNotAtAll_IsNotJudgedBelowAsync() {
    // KeyInner is not described and KeyAddress is a value (a converter of its own): neither has members to compare, so
    // only the members of the types that are objects are judged.
    var options = new JsonSerializerOptions { TypeInfoResolver = new PartialResolver() };
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);

    var mismatches = DocumentKeyAgreement.MismatchesOf(model, options);

    await Assert.That(_lines(mismatches)).IsEqualTo(string.Join(" | ",
      "data:Address model=Address serializer=adr",
      "data:Inner model=inr serializer=Inner",
      "data:Lines model=lns serializer=Lines",
      "data:Lines.Package model=Package serializer=pkg"));
  }

  private sealed class PartialResolver : System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver {
    public System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) {
      if (type == typeof(KeyInner)) {
        return null;
      }
      if (type == typeof(KeyAddress)) {
        return System.Text.Json.Serialization.Metadata.JsonMetadataServices.CreateValueInfo<KeyAddress>(options, new AddressAsText());
      }
      return ((System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver)DocumentKeyFixtureJsonContext.Default).GetTypeInfo(type, options);
    }
  }

  private sealed class AddressAsText : System.Text.Json.Serialization.JsonConverter<KeyAddress> {
    public override KeyAddress Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
      new() { Street = reader.GetString() ?? string.Empty };

    public override void Write(Utf8JsonWriter writer, KeyAddress value, JsonSerializerOptions options) =>
      writer.WriteStringValue(value.Street);
  }

  [Test]
  public async Task AMemberEntityFrameworkHoldsNoPropertyFor_IsMatchedByItsOwnNameAsync() {
    var info = DocumentKeyFixtures.WithoutProviders().GetTypeInfo(typeof(KeyModel));

    await Assert.That(DocumentKeyAgreement.SerializerKeyOf(info, null, "Title")).IsEqualTo("Title");
    await Assert.That(DocumentKeyAgreement.SerializerKeyOf(info, null, "Missing")).IsNull();
  }

  [Test]
  public async Task TheException_RequiresItsMembersAsync() {
    await Assert.That(() => new DocumentKeyMismatchException(null!)).Throws<ArgumentNullException>();
  }
}
