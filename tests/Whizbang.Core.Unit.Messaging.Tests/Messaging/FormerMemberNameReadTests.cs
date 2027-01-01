// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tags;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>A renamed member of a positional record, which only its constructor sets.</summary>
[SchemaVersion(3)]
public sealed record BuyerRenamed(
  [property: StreamId] Guid Id,
  [property: InVersions(Through = 1, Name = "CustomerName", Reason = "A buyer may be no customer"),
             InVersions(From = 2, Through = 2, Name = "Purchaser", Reason = "Said more plainly")] string Buyer,
  [property: InVersions(Through = 2, Name = "Pieces", Reason = "Counted in units")] int Units) : IEvent;

/// <summary>Renamed members that are set after construction, before it, and read under a JSON name of their own.</summary>
[SchemaVersion(2)]
public sealed class OrderRenamed : IEvent {
  /// <summary>The stream.</summary>
  [StreamId] public Guid Id { get; init; }
  /// <summary>Keeps its initializer when neither name is there.</summary>
  [InVersions(Through = 1, Name = "Remark", Reason = "Renamed")] public string Note { get; init; } = "none";
  /// <summary>Set at construction, because it is required.</summary>
  [InVersions(Through = 1, Name = "Customer", Reason = "Renamed")] public required string Buyer { get; init; }
  /// <summary>Has a JSON name of its own.</summary>
  [JsonPropertyName("limit"), InVersions(Through = 1, Name = "max", Reason = "Renamed")] public int Limit { get; set; } = 25;
}

/// <summary>Carried by messages, and renamed in: each member is set in another way.</summary>
public sealed record PlaceCarried {
  /// <summary>Was Street, and Road before that.</summary>
  [FormerName("Street"), FormerName("Road")] public required string FirstLine { get; init; }
  /// <summary>Was Zip.</summary>
  [FormerName("Zip")] public string PostalCode { get; init; } = "none";
}

/// <summary>A positional record messages carry.</summary>
public sealed record LineCarried([property: FormerName("Product")] string Article, int Units);

/// <summary>Carries them, alone and in a list.</summary>
[SchemaVersion(2, Reason = "Places and lines say more plainly what they hold")]
public sealed record OrderCarrying([property: StreamId] Guid Id, PlaceCarried Home, IReadOnlyList<LineCarried> Lines) : IEvent;

/// <summary>An event whose key property was renamed.</summary>
[Superseding, SchemaVersion(2)]
public sealed record RegionRenamed(
  [property: StreamId] Guid Id,
  [property: SupersedingKey, InVersions(Through = 1, Name = "Area", Reason = "Renamed")] Guid RegionId) : IEvent;

/// <summary>Stands for another service's message, and reads it from before and after its sender renamed a member.</summary>
[RepresentsMessage("Elsewhere.Sales.Renamed, Elsewhere.Contracts")]
public sealed record RenamedElsewhere([property: StreamId] Guid Id) : IEvent {
  /// <summary>Required under either name.</summary>
  [InVersions(Through = 1, Name = "CustomerName", Reason = "Their version 2")] public required string Buyer { get; init; }
}

/// <summary>Renamed members whose names differ in case only, from their own name and from each other's.</summary>
[SchemaVersion(2)]
public sealed record CaseRenamed : IEvent {
  /// <summary>The stream.</summary>
  [StreamId] public Guid Id { get; init; }
  /// <summary>Was in another case.</summary>
  [InVersions(Through = 1, Name = "cityName", Reason = "Cased like the rest")] public string CityName { get; init; } = "";
  /// <summary>Was called what the next one was called, but for its case.</summary>
  [InVersions(Through = 1, Name = "code", Reason = "Renamed")] public string PostalCode { get; init; } = "";
  /// <summary>See the one before.</summary>
  [InVersions(Through = 1, Name = "Code", Reason = "Renamed")] public string CountryCode { get; init; } = "";
}

/// <summary>Uses a former name again for something else, which the build refuses where it checks contracts (WHIZ228); it doesn't here.</summary>
[SchemaVersion(3)]
public sealed record NameUsedAgain : IEvent {
  /// <summary>The stream.</summary>
  [StreamId] public Guid Id { get; init; }
  /// <summary>Was called Total.</summary>
  [InVersions(Through = 1, Name = "Total", Reason = "Says which")] public decimal Net { get; init; }
  /// <summary>Came later, under the name the other one had.</summary>
  [InVersions(From = 3, Reason = "Tax included")] public decimal Total { get; init; }
}

/// <summary>
/// #3375: a message written before a member was renamed holds it under the name it had. It is read into the renamed member;
/// before, it was read as missing, and the member had its default.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
[Category("JsonSerialization")]
[Category("MessageContracts")]
public class FormerMemberNameReadTests {
  private static readonly JsonSerializerOptions _options = JsonContextRegistry.CreateCombinedOptions();
  private static readonly Guid _id = Guid.CreateVersion7();

  private static T _read<T>(string members) =>
    (T)JsonSerializer.Deserialize($$"""{ "Id": "{{_id}}"{{members}} }""", _options.GetTypeInfo(typeof(T)))!;

  [Test]
  [Arguments(""", "CustomerName": "Ann", "Pieces": 3""")]
  [Arguments(""", "Purchaser": "Ann", "Pieces": 3""")]
  [Arguments(""", "Buyer": "Ann", "Units": 3""")]
  [Arguments(""", "CustomerName": "Ann", "Units": 3, "Buyer": "Ann", "Pieces": 3""")]
  public async Task APositionalRecord_IsReadUnderEveryNameItsMembersHadAsync(string members) {
    await Assert.That(_read<BuyerRenamed>(members)).IsEqualTo(new BuyerRenamed(_id, "Ann", 3));
  }

  [Test]
  public async Task AMemberInitializedOrRequired_IsReadUnderItsFormerNameAsync() {
    var old = _read<OrderRenamed>(""", "Remark": "ring twice", "Customer": "Ann", "max": 7""");

    await Assert.That((old.Id, old.Note, old.Buyer, old.Limit)).IsEqualTo((_id, "ring twice", "Ann", 7));
  }

  /// <summary>A carried type has no versions of its own, so a former name is all it says, and it is read wherever it is carried.</summary>
  [Test]
  [Arguments("Street", "Product")]
  [Arguments("Road", "Product")]
  [Arguments("FirstLine", "Article")]
  public async Task AMemberOfACarriedType_IsReadUnderEveryNameItHadAsync(string line, string article) {
    var read = _read<OrderCarrying>($$""", "Home": { "{{line}}": "Elm 1", "Zip": "12345" }, "Lines": [ { "{{article}}": "Pen", "Units": 3 } ]""");

    await Assert.That(read.Home).IsEqualTo(new PlaceCarried { FirstLine = "Elm 1", PostalCode = "12345" });
    await Assert.That(read.Lines.Single()).IsEqualTo(new LineCarried("Pen", 3));
    await Assert.That(JsonSerializer.Serialize(read, _options.GetTypeInfo(typeof(OrderCarrying)))).DoesNotContain("Street").And.DoesNotContain("Zip").And.DoesNotContain("Product");
  }

  [Test]
  public async Task UnderNeitherName_AMemberIsReadAsItAlwaysWasAsync() {
    var empty = _read<OrderRenamed>("");

    await Assert.That((empty.Note, empty.Limit)).IsEqualTo(("none", 25)).Because("a member the message lacks keeps its initializer");
    await Assert.That(empty.Buyer).IsNull();
    await Assert.That(_read<BuyerRenamed>("")).IsEqualTo(new BuyerRenamed(_id, null!, 0));
  }

  [Test]
  public async Task AMessage_IsWrittenUnderItsOwnNamesOnlyAsync() {
    var written = JsonSerializer.Serialize(_read<OrderRenamed>(""", "Remark": "x", "Customer": "Ann", "max": 7"""), _options.GetTypeInfo(typeof(OrderRenamed)));

    using var document = JsonDocument.Parse(written);
    await Assert.That(document.RootElement.EnumerateObject().Select(static m => m.Name).ToArray()).IsEquivalentTo(["Id", "Note", "Buyer", "limit"]);
  }

  [Test]
  public async Task WhatReadsAMessagesJsonByName_KnowsTheFormerOnesAsync() {
    var region = Guid.CreateVersion7();
    var name = TypeNameFormatter.Format(typeof(RegionRenamed));

    await Assert.That(SupersedingEvents.KeyOf(JsonElement.Parse($$"""{ "Id": "{{_id}}", "Area": "{{region}}" }"""), name, _options)).IsEqualTo(region.ToString())
      .Because("without its key the event would never be superseded");
    await Assert.That(SupersedingEvents.KeyOf(JsonElement.Parse($$"""{ "Id": "{{_id}}" }"""), name, _options)).IsNull();
    await Assert.That(MessageChanges.ForEvent(typeof(BuyerRenamed)).EventProperties).IsEquivalentTo(["Id", "Buyer", "Units"])
      .Because("a former name is no member of the message");
  }

  [Test]
  [Arguments("CustomerName")]
  [Arguments("Buyer")]
  public async Task AStandIn_ReadsAMessageFromBeforeAndAfterItsSenderRenamedAMemberAsync(string sentAs) {
    var read = new JsonLifecycleMessageDeserializer(_options).DeserializeFromJsonElement(
      JsonElement.Parse($$"""{ "Id": "{{_id}}", "{{sentAs}}": "Ann" }"""), "Elsewhere.Sales.Renamed, Elsewhere.Contracts");

    await Assert.That(((RenamedElsewhere)read).Buyer).IsEqualTo("Ann");
  }

  [Test]
  public async Task NamesThatDifferInCaseOnly_StillLeaveTheTypeReadableAsync() {
    // Names are matched without regard to case, so the same name twice would refuse every message of the type.
    var read = _read<CaseRenamed>(""", "cityName": "Oslo", "code": "0150", "CountryCode": "NO" """);

    await Assert.That((read.CityName, read.PostalCode, read.CountryCode)).IsEqualTo(("Oslo", "", "NO")).Because("nothing says whose 'code' it is");
  }

  [Test]
  public async Task AFormerNameThatIsAnotherMembersNow_BelongsToThatOneAsync() {
    var read = _read<NameUsedAgain>(""", "Net": 1, "Total": 2""");

    await Assert.That((read.Net, read.Total)).IsEqualTo((1m, 2m));
    await Assert.That(_read<NameUsedAgain>(""", "Total": 2""").Net).IsEqualTo(0m).Because("nothing tells whose the value was, so the name says what it says today");
  }
}
