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
/// What the document options of a context's model are: the persistence profile's own when both writers agree, refused
/// when they do not, and the serializer aligned with Entity Framework's keys when the model opts in (#3139).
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

  [Test]
  public async Task AModelWhoseWritersAgree_IsWrittenWithTheDocumentOptionsThemselvesAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Agreed);

    await Assert.That(DocumentKeyAgreement.DocumentOptionsFor(model)).IsSameReferenceAs(PerspectiveDocumentSerialization.Options);
  }

  [Test]
  public async Task AModelWhoseWritersDisagree_IsRefused_ByDefaultAsync() {
    var model = DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed);

    var refused = await Assert.That(() => DocumentKeyAgreement.DocumentOptionsFor(model)).Throws<DocumentKeyMismatchException>();

    await Assert.That(refused!.Mismatches.Select(m => m.MemberPath).ToList())
      .IsEquivalentTo(["Address", "Inner", "Inner.City", "Inner.Town", "Lines", "Lines.Package"]);
  }

  [Test]
  public async Task TheSetting_DefaultsToRefuse_AndIsReadBackFromTheModelAsync() {
    await Assert.That(DocumentKeyAlignmentModelExtensions.AlignmentOf(DocumentKeyFixtures.Model(DocumentKeyFixtures.Renamed)))
      .IsEqualTo(DocumentKeyAlignment.Refuse);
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

    await Assert.That(json).IsEqualTo(
      """{"Title":"t","nt":"n","inr":{"cty":"Springfield","twn":{"Name":"Shelbyville"}},"Address":{"Street":"Main"},"lns":[{"Sku":"a","Package":{"Street":"Dock"}}]}""");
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
  [NotInParallel("JsonContextRegistry")]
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

  // The startup check rides the options extension every generated context carries.
  private sealed class RefusingContext(DbContextOptions<RefusingContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => DocumentKeyFixtures.Renamed(modelBuilder);
  }

  private sealed class AligningContext(DbContextOptions<AligningContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => _aligned(modelBuilder);
  }

  private static DbContextOptions<TContext> _options<TContext>() where TContext : DbContext =>
    new DbContextOptionsBuilder<TContext>()
      .UseNpgsql("Host=localhost;Database=probe;Username=u;Password=p", npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  [Test]
  public async Task AContextWhoseWritersDisagree_FailsWhenItsModelIsBuiltAsync() {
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
}
