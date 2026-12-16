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
    await Assert.That(exception.Message).Contains("UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel)", StringComparison.Ordinal);
    await Assert.That(exception.Message).Contains("HasJsonPropertyName", StringComparison.Ordinal);
  }
}
