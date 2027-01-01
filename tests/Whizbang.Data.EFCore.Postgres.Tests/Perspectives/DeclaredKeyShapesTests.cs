// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>A stroke only an event carries, so its required member is read tolerantly.</summary>
public sealed record DeclaredHistoryStroke {
  /// <summary>Declared <c>w</c>.</summary>
  [JsonPropertyName("w")]
  public required double Width { get; init; }

  /// <summary>Optional.</summary>
  public int Layer { get; init; }
}

/// <summary>The event that carries the stroke.</summary>
/// <param name="Id">The stream.</param>
/// <param name="Strokes">The strokes.</param>
public sealed record DeclaredHistoryStrokesDrawn([property: StreamId] Guid Id, List<DeclaredHistoryStroke> Strokes) : IEvent;

/// <summary>
/// Where the declared names come from (#1874): what reads a document says what it is called. A document Entity
/// Framework maps is described by its model, with required members taken from the serializer's metadata for the same
/// type; a document stored as one value is described by the serializer's metadata alone. Neither is reflection.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/DeclaredKeyShapes.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/DeclaredKeyShape.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/DeclaredKeyTable.cs</code-under-test>
[Category("Shard1")]
public class DeclaredKeyShapesTests {
  private const string POINT = "{\"x\"!,\"y\"!}";

  // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
  private static DeclaredNamesDbContext _context() =>
    new(new DbContextOptionsBuilder<DeclaredNamesDbContext>()
      .UseNpgsql("Host=localhost;Database=probe;Username=u;Password=p")
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  [Test]
  public async Task AMappedDocument_IsDescribedByTheModel_WithRequiredMembersFromTheSerializerAsync() {
    await using var context = _context();

    var table = DeclaredKeyShapes.ForModel(context.Model, PerspectiveDocumentSerialization.Options)
      .Single(t => t.Table == "wh_per_declared_picture__store");

    var data = table.Columns.Single(c => c.Column == "data").Shape.Describe();
    await Assert.That(data).Contains("\"title\"").And.Contains("\"Objects\":[{")
      .And.Contains("\"color\"").And.Contains($"\"Points\":[{POINT}]");
    await Assert.That(table.Columns.Select(c => c.Column)).Contains("scope")
      .Because("the framework's own documents are documents like any other");
    await Assert.That(table.JournalName).StartsWith("declared-names:wh_per_declared_picture__store:");
  }

  /// <summary>
  /// A mapped type the serializer's options do not describe still has every member the model maps, none of them
  /// required: required comes only from the serializer's metadata, and without it nothing is asserted (#2565).
  /// </summary>
  [Test]
  public async Task AMappedDocument_TheSerializerDoesNotDescribe_HasItsMembers_NoneRequiredAsync() {
    await using var context = _context();
    var describesNothing = new System.Text.Json.JsonSerializerOptions {
      TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(),
    };

    var table = DeclaredKeyShapes.ForModel(context.Model, describesNothing)
      .Single(t => t.Table == "wh_per_declared_picture__store");

    var data = table.Columns.Single(c => c.Column == "data").Shape.Describe();
    await Assert.That(data).Contains("\"title\"").And.Contains("\"Points\":[{\"x\",\"y\"}]")
      .Because("the members come from the model, which maps them whatever the serializer knows");
    await Assert.That(data).DoesNotContain("!")
      .Because("required comes only from the serializer's metadata, which says nothing about these types");
  }

  [Test]
  public async Task AnOpaqueDocument_IsDescribedByTheSerializerAsync() {
    await using var context = _context();

    var table = DeclaredKeyShapes.ForModel(context.Model, PerspectiveDocumentSerialization.Options)
      .Single(t => t.Table == "wh_per_declared_sketch__store");

    await Assert.That(table.Columns.Single(c => c.Column == "data").Shape.Describe())
      .Contains("\"Points\":[{").And.Contains("\"x\"!").And.Contains("\"y\"!").And.Contains("\"title\"");
  }

  [Test]
  public async Task TheSerializerShape_SkipsNumbersAndDictionariesAsync() {
    var shape = DeclaredKeyShape.FromSerializer(PerspectiveDocumentSerialization.Options, typeof(PerspectiveScope))!;

    await Assert.That(shape.Describe()).Contains("\"t\"")
      .Because("the scope declares its short names, which is what the rewrite compares against");
    await Assert.That(DeclaredKeyShape.FromSerializer(PerspectiveDocumentSerialization.Options, typeof(int))).IsNull()
      .Because("a number has no keys");
    await Assert.That(DeclaredKeyShape.FromSerializer(PerspectiveDocumentSerialization.Options, typeof(Dictionary<string, DeclaredPoint>))).IsNull()
      .Because("a dictionary's keys are data, not declared names");
  }

  [Test]
  public async Task APromotedJsonbColumn_IsADocument_UnlessItIsADictionaryAsync() {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var context = new JsonbColumnsDbContext(new DbContextOptionsBuilder<JsonbColumnsDbContext>()
      .UseNpgsql("Host=localhost;Database=probe;Username=u;Password=p")
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    var table = DeclaredKeyShapes.ForModel(context.Model, PerspectiveDocumentSerialization.Options)
      .Single(t => t.Table == "wh_per_jsonb_extracted_item__store");

    await Assert.That(table.Columns.Select(c => c.Column)).Contains("labels").And.Contains("place")
      .Because("a column holding objects is read by the serializer, so its keys are declared ones");
    await Assert.That(table.Columns.Select(c => c.Column)).DoesNotContain("grid_filter")
      .Because("a dictionary's keys are data");
  }

  [Test]
  public async Task ASelfReferencingType_IsDescribedToTheCycleAsync() {
    OpaqueNodeFixture.EnsureRegistered();

    var shape = DeclaredKeyShape.FromSerializer(PerspectiveDocumentSerialization.Options, typeof(OpaqueNode))!;

    await Assert.That(shape.Describe()).IsEqualTo("{\"Id\",\"At\",\"Next\"}")
      .Because("the walk stops where the type contains itself, rather than recursing forever");
  }

  [Test]
  public async Task AModelNothingDescribes_HasNoTableAsync() {
    var tables = DeclaredKeyTable.ForSerializedModels(
      [new PerspectiveDocumentModel("wh_per_unknown__store", typeof(DeclaredKeyShapesTests))], PerspectiveDocumentSerialization.Options);

    await Assert.That(tables.Single().Columns.Select(c => c.Column)).DoesNotContain("data")
      .Because("a type the serializer cannot describe contributes no document");
  }

  [Test]
  public async Task TheJournalName_ChangesWithTheShapeAsync() {
    var a = new DeclaredKeyTable("wh_per_a__store", [new DeclaredKeyColumn("data", DeclaredKeyShape.ForObject(new DeclaredMember("x")))]);
    var b = new DeclaredKeyTable("wh_per_a__store", [new DeclaredKeyColumn("data", DeclaredKeyShape.ForObject(new DeclaredMember("x", IsRequired: true)))]);
    var c = new DeclaredKeyTable("wh_per_a__store", [new DeclaredKeyColumn("data", DeclaredKeyShape.ForObject(new DeclaredMember("x")))]);

    await Assert.That(a.JournalName).IsNotEqualTo(b.JournalName)
      .Because("a model that declares something new is checked again, once");
    await Assert.That(a.JournalName).IsEqualTo(c.JournalName);
  }

  /// <summary>
  /// #3360: the recorded name of a table's check covers what its metadata declared before the snapshot count was added,
  /// so the release that adds the count does not scan every perspective table again at startup.
  /// </summary>
  [Test]
  public async Task TheSnapshotCount_DoesNotChangeWhatATableIsRecordedUnderAsync() {
    var table = DeclaredKeyTable.ForSerializedModels(
      [new PerspectiveDocumentModel("wh_per_unknown__store", typeof(DeclaredKeyShapesTests))], PerspectiveDocumentSerialization.Options).Single();
    var scope = table.Columns.Single(c => c.Column == "scope");
    var before = new DeclaredKeyTable(table.Table, [
      new DeclaredKeyColumn("metadata", DeclaredKeyShape.ForObject(
        new DeclaredMember("EventType"), new DeclaredMember("EventId"), new DeclaredMember("Timestamp"), new DeclaredMember("CorrelationId"),
        new DeclaredMember("CausationId"), new DeclaredMember("CommitSequence"), new DeclaredMember("LifeId"))),
      scope,
    ]);

    await Assert.That(table.Columns.Single(c => c.Column == "metadata").Shape.Describe()).Contains("EventsSinceSnapshot")
      .Because("the control: the metadata's reader declares the count");
    await Assert.That(table.ContentHash).IsEqualTo(before.ContentHash);
    await Assert.That(table.JournalName).IsEqualTo(before.JournalName);
  }

  [Test]
  public async Task AMemberDeclaredRequired_ThatTheReaderTolerates_IsStillRequiredInTheShapeAsync() {
    var before = DeclaredKeyShape.FromSerializer(PerspectiveDocumentSerialization.Options, typeof(DeclaredHistoryStroke))!.Describe();
    DeclaredRequiredMembers.Register(typeof(DeclaredHistoryStroke), "w");

    var after = DeclaredKeyShape.FromSerializer(PerspectiveDocumentSerialization.Options, typeof(DeclaredHistoryStroke))!.Describe();

    await Assert.That(before).IsEqualTo("{\"Layer\",\"w\"}")
      .Because("a type an event carries is read tolerantly, so the serializer's metadata does not mark the member");
    await Assert.That(after).IsEqualTo("{\"Layer\",\"w\"!}")
      .Because("a type a row shares with an event is declared to the startup check, which reports rows missing it");
  }
}
