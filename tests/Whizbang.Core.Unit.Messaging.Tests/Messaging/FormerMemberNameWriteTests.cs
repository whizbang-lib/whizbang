// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>Renamed members that are left out when they hold nothing.</summary>
[SchemaVersion(2, Reason = "Names")]
public sealed record NoteRenamed : IEvent {
  /// <summary>The stream.</summary>
  [StreamId] public Guid Id { get; init; }
  /// <summary>Was Remark.</summary>
  [InVersions(Through = 1, Name = "Remark", Reason = "Names")] public string? Note { get; init; }
  /// <summary>Was Count, and is left out at zero.</summary>
  [InVersions(Through = 1, Name = "Count", Reason = "Names"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Units { get; init; }
}

/// <summary>
/// #3375: a service that was deployed sends to one that was not. What it renamed is still written under the old name, so the
/// older service finds it.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Serialization/FormerNameWriting.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
[Category("JsonSerialization")]
[Category("MessageContracts")]
public class FormerMemberNameWriteTests {
  private static readonly JsonSerializerOptions _messages = JsonContextRegistry.CreateCombinedOptions();
  private static readonly JsonSerializerOptions _documents = JsonContextRegistry.CreateCombinedOptions(SerializationProfile.Persistence);
  private static readonly Guid _id = Guid.CreateVersion7();

  private static JsonElement _written<T>(T value, JsonSerializerOptions options) => JsonSerializer.SerializeToElement(value, options.GetTypeInfo(typeof(T)));

  private static string[] _names(JsonElement json) => [.. json.EnumerateObject().Select(static m => m.Name)];

  [Test]
  public async Task AMessage_IsWrittenUnderEveryNameItsMembersHad_WithOneValueAsync() {
    using var _ = FormerNameWriting.DecideForTesting(isNeeded: true);

    var written = _written(new BuyerRenamed(_id, "Ann", 3), _messages);

    await Assert.That(_names(written)).IsEquivalentTo(["Id", "Buyer", "CustomerName", "Purchaser", "Units", "Pieces"]);
    await Assert.That((written.GetProperty("Buyer").GetString(), written.GetProperty("CustomerName").GetString(), written.GetProperty("Purchaser").GetString())).IsEqualTo(("Ann", "Ann", "Ann"));
    await Assert.That((written.GetProperty("Units").GetInt32(), written.GetProperty("Pieces").GetInt32())).IsEqualTo((3, 3));
    await Assert.That(written.Deserialize(_messages.GetTypeInfo(typeof(BuyerRenamed)))).IsEqualTo(new BuyerRenamed(_id, "Ann", 3));
  }

  [Test]
  public async Task WithNoReaderThatNeedsThem_OnlyItsOwnNamesAreWrittenAsync() {
    using var _ = FormerNameWriting.DecideForTesting(isNeeded: false);

    await Assert.That(_names(_written(new BuyerRenamed(_id, "Ann", 3), _messages))).IsEquivalentTo(["Id", "Buyer", "Units"]);
  }

  [Test]
  public async Task AsLongAsNothingIsKnown_TheyAreWrittenAsync() {
    await Assert.That(_names(_written(new BuyerRenamed(_id, "Ann", 3), _messages))).Contains("CustomerName").Because("a reader nobody has heard from may be behind");
  }

  [Test]
  public async Task AMemberLeftOut_IsLeftOutUnderEveryNameAsync() {
    await Assert.That(_names(_written(new NoteRenamed { Id = _id }, _messages))).IsEquivalentTo(["Id"]);
    await Assert.That(_names(_written(new NoteRenamed { Id = _id, Note = "x", Units = 1 }, _messages))).IsEquivalentTo(["Id", "Note", "Remark", "Units", "Count"]);
  }

  [Test]
  public async Task ACarriedType_IsWrittenSoInAMessage_AndNeverInADocumentAsync() {
    var place = new PlaceCarried { FirstLine = "Elm 1", PostalCode = "12345" };

    var sent = _written(new OrderCarrying(_id, place, [new LineCarried("Pen", 3)]), _messages);

    await Assert.That(_names(sent.GetProperty("Home"))).IsEquivalentTo(["FirstLine", "Street", "Road", "PostalCode", "Zip"]);
    await Assert.That(_names(sent.GetProperty("Lines")[0])).IsEquivalentTo(["Article", "Product", "Units"]);
    await Assert.That(_names(_written(place, _documents))).IsEquivalentTo(["FirstLine", "PostalCode"]).Because("a read model that holds one is stored by these options");
  }

  /// <summary>Nothing Whizbang writes holds two values for one member. Another sender's message might: the member's own name wins.</summary>
  [Test]
  [Arguments(""" "CustomerName": "old", "Buyer": "new" """)]
  [Arguments(""" "Buyer": "new", "CustomerName": "old" """)]
  public async Task TwoNamesWithTwoValues_AreReadAsTheMembersOwnAsync(string members) {
    var read = JsonSerializer.Deserialize("{ \"Id\": \"" + _id + "\"," + members + "}", _messages.GetTypeInfo(typeof(BuyerRenamed)));

    await Assert.That(((BuyerRenamed)read!).Buyer).IsEqualTo("new");
  }
}
