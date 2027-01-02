// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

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

  // As every path that sends or stores a message writes its payload.
  private static JsonElement _sent<T>(T message) where T : IMessage => new EnvelopeSerializer(_messages).SerializeEnvelope(new MessageEnvelope<T> {
    MessageId = MessageId.New(),
    Payload = message,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
  }).JsonEnvelope.Payload;

  private static JsonElement _written<T>(T value, JsonSerializerOptions options) => JsonSerializer.SerializeToElement(value, options.GetTypeInfo(typeof(T)));

  private static string[] _names(JsonElement json) => [.. json.EnumerateObject().Select(static m => m.Name)];

  [Test]
  public async Task AMessage_IsWrittenUnderEveryNameItsMembersHad_WithOneValueAsync() {
    using var _ = FormerNameWriting.DecideForTesting(isNeeded: true);

    var written = _sent(new BuyerRenamed(_id, "Ann", 3));

    await Assert.That(_names(written)).IsEquivalentTo(["Id", "Buyer", "CustomerName", "Purchaser", "Units", "Pieces"]);
    await Assert.That((written.GetProperty("Buyer").GetString(), written.GetProperty("CustomerName").GetString(), written.GetProperty("Purchaser").GetString())).IsEqualTo(("Ann", "Ann", "Ann"));
    await Assert.That((written.GetProperty("Units").GetInt32(), written.GetProperty("Pieces").GetInt32())).IsEqualTo((3, 3));
    await Assert.That(written.Deserialize(_messages.GetTypeInfo(typeof(BuyerRenamed)))).IsEqualTo(new BuyerRenamed(_id, "Ann", 3));
  }

  [Test]
  public async Task WithNoReaderThatNeedsThem_OnlyItsOwnNamesAreWrittenAsync() {
    using var _ = FormerNameWriting.DecideForTesting(isNeeded: false);

    await Assert.That(_names(_sent(new BuyerRenamed(_id, "Ann", 3)))).IsEquivalentTo(["Id", "Buyer", "Units"]);
  }

  [Test]
  public async Task AsLongAsNothingIsKnown_TheyAreNeededAsync() {
    await Assert.That(FormerNameWriting.IsNeededBy([])).IsTrue().Because("a process that keeps no directory can't know who is behind");
    await Assert.That(FormerNameWriting.IsNeededBy([Addressing.AddressingTestDoubles.Directory().Directory])).IsTrue().Because("one that has heard nobody yet knows no more");
  }

  [Test]
  public async Task AMemberLeftOut_IsLeftOutUnderEveryNameAsync() {
    using var _ = FormerNameWriting.DecideForTesting(isNeeded: true);

    await Assert.That(_names(_sent(new NoteRenamed { Id = _id }))).IsEquivalentTo(["Id"]);
    await Assert.That(_names(_sent(new NoteRenamed { Id = _id, Note = "x", Units = 1 }))).IsEquivalentTo(["Id", "Note", "Remark", "Units", "Count"]);
  }

  [Test]
  public async Task ACarriedType_IsWrittenSoInAMessage_AndNeverInADocumentAsync() {
    using var _ = FormerNameWriting.DecideForTesting(isNeeded: true);
    var place = new PlaceCarried { FirstLine = "Elm 1", PostalCode = "12345" };

    var sent = _sent(new OrderCarrying(_id, place, [new LineCarried("Pen", 3)]));

    await Assert.That(_names(sent.GetProperty("Home"))).IsEquivalentTo(["FirstLine", "Street", "Road", "PostalCode", "Zip"]);
    await Assert.That(_names(sent.GetProperty("Lines")[0])).IsEquivalentTo(["Article", "Product", "Units"]);
    await Assert.That(_names(_written(place, _documents))).IsEquivalentTo(["FirstLine", "PostalCode"]).Because("a read model that holds one is stored by these options");
  }

  /// <summary>A service may answer a client with a message, and hide a field of it by its name. Under another name it would show.</summary>
  [Test]
  public async Task AMessageWrittenForAClient_HasItsOwnNamesOnlyAsync() {
    using var needed = FormerNameWriting.DecideForTesting(isNeeded: true);
    await Assert.That(_names(_sent(new BuyerRenamed(_id, "Ann", 3)))).Contains("CustomerName").Because("a service may read it");

    await Assert.That(_names(_written(new BuyerRenamed(_id, "Ann", 3), _messages))).IsEquivalentTo(["Id", "Buyer", "Units"]);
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
