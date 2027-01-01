// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Whizbang.Core.Integration.Tests.Versioning;

/// <summary>What one build makes of one message another build sent, today.</summary>
/// <param name="Sender">The build that sent it.</param>
/// <param name="Reader">The build that received it.</param>
/// <param name="Message">The message type's name in the sender's build.</param>
/// <param name="Result">The whole result the reading process writes for it.</param>
/// <param name="Gap">What is lost in that result, by design and documented; null when nothing is.</param>
public sealed record IndependentDeployExchange(string Sender, string Reader, string Message, JsonObject Result, string? Gap = null) {
  private const string NO_LOCAL_CONSUMER = "no_local_consumer";
  private const string E = IndependentDeployHosts.EARLIER;
  private const string L = IndependentDeployHosts.LATER;

  private const string TRANSFER = """{"Payment":{"$type":"TransferPayment","Reference":"T1"}}""";
  private const string CARD = """{"Payment":{"$type":"CardPayment","LastFour":"4242"}}""";
  private const string UNIT = """{"ShipTo":{"Street":"Main","Unit":"4B"}}""";
  private const string UNIT_AND_SUITE = """{"ShipTo":{"Street":"Main","Unit":"4B","Suite":"4B"}}""";
  private const string BOTH_NAMES = """{"BuyerName":"Ada","CustomerName":"Ada"}""";
  private const string SUITE = """{"ShipTo":{"Street":"Main","Suite":"4B"}}""";

  /// <summary>Every message of every pair of builds.</summary>
  public static IReadOnlyList<IndependentDeployExchange> All { get; } = [
    // The controls: a build reading its own messages.
    _whole(E, E, "Unchanged", """{"Customer":"Ada"}"""),
    _whole(E, E, "OptionalFieldAdded"),
    _whole(E, E, "RequiredFieldAdded"),
    _whole(E, E, "RequiredFieldRemoved", """{"LegacyCode":"L1"}"""),
    _whole(E, E, "FieldRenamed", """{"CustomerName":"Ada"}"""),
    _whole(E, E, "FieldTypeChanged", """{"Quantity":12}"""),
    _whole(E, E, "FieldWidened", """{"Amount":2}"""),
    _whole(E, E, "EnumMemberAdded", """{"Status":0}"""),
    _whole(E, E, "NestedFieldRenamed", SUITE),
    _whole(E, E, "DerivedTypeAdded", CARD),
    _whole(E, E, "CommandOptionalFieldAdded"),
    _whole(E, E, "MessageBeforeRename"),

    _whole(L, L, "Unchanged", """{"Customer":"Ada"}"""),
    _whole(L, L, "OptionalFieldAdded", """{"Note":"later"}"""),
    _whole(L, L, "RequiredFieldAdded", """{"Region":"north"}"""),
    _whole(L, L, "RequiredFieldRemoved", """{"LegacyCode":"none"}"""),
    _partlyRead(L, L, "FieldRenamed", BOTH_NAMES, """{"BuyerName":"Ada"}"""),
    _whole(L, L, "FieldTypeChanged", """{"Quantity":12,"QuantityText":"12"}"""),
    _whole(L, L, "FieldWidened", """{"Amount":2,"ExactAmount":1.5}"""),
    _whole(L, L, "EnumMemberAdded", """{"Status":1}"""),
    _partlyRead(L, L, "NestedFieldRenamed", UNIT_AND_SUITE, UNIT),
    _whole(L, L, "DerivedTypeAdded", TRANSFER),
    _whole(L, L, "CommandOptionalFieldAdded", """{"Note":"later"}"""),
    _whole(L, L, "MessageAdded"),
    _whole(L, L, "MessageAfterRename"),

    // A service that was not deployed sends to one that was.
    _whole(E, L, "Unchanged", """{"Customer":"Ada"}"""),
    _whole(E, L, "OptionalFieldAdded"),
    _whole(E, L, "RequiredFieldAdded"),
    _whole(E, L, "RequiredFieldRemoved", """{"LegacyCode":"L1"}"""),
    _partlyRead(E, L, "FieldRenamed", """{"CustomerName":"Ada"}""", """{"BuyerName":"Ada"}"""),
    _whole(E, L, "FieldTypeChanged", """{"Quantity":12}"""),
    _whole(E, L, "FieldWidened", """{"Amount":2}"""),
    _whole(E, L, "EnumMemberAdded", """{"Status":0}"""),
    _partlyRead(E, L, "NestedFieldRenamed", SUITE, UNIT),
    _whole(E, L, "DerivedTypeAdded", CARD),
    _whole(E, L, "CommandOptionalFieldAdded"),
    // The reader's ledger records the former name, so the message is its own type's under the name it was sent with.
    _whole(E, L, "MessageBeforeRename"),

    // A service that was deployed sends to one that was not.
    _whole(L, E, "Unchanged", """{"Customer":"Ada"}"""),
    _partlyRead(L, E, "OptionalFieldAdded", """{"Note":"later"}""", "{}"),
    _partlyRead(L, E, "RequiredFieldAdded", """{"Region":"north"}""", "{}"),
    _whole(L, E, "RequiredFieldRemoved", """{"LegacyCode":"none"}"""),
    _partlyRead(L, E, "FieldRenamed", BOTH_NAMES, """{"CustomerName":"Ada"}"""),
    _partlyRead(L, E, "FieldTypeChanged", """{"Quantity":12,"QuantityText":"12"}""", """{"Quantity":12}"""),
    _partlyRead(L, E, "FieldWidened", """{"Amount":2,"ExactAmount":1.5}""", """{"Amount":2}"""),
    _whole(L, E, "EnumMemberAdded", """{"Status":1}""") with {
      Gap = "a limit: the receptor gets a status its build has no member for, without a word",
    },
    _partlyRead(L, E, "NestedFieldRenamed", UNIT_AND_SUITE, SUITE),
    _held(L, E, "DerivedTypeAdded", TRANSFER,
      "Read unrecognized type discriminator id 'TransferPayment'. Path: $.Payment | LineNumber: 0 | BytePositionInLine: 50."),
    _partlyRead(L, E, "CommandOptionalFieldAdded", """{"Note":"later"}""", "{}"),
    _discarded(L, E, "MessageAdded", "a limit: a message the reader has nothing for is discarded, and a later build that wants it asks for its history"),
    // Recognized by its key, and stored under the name it was sent with.
    _whole(L, E, "MessageAfterRename"),
  ];

  /// <summary>Exchanges that lose nothing.</summary>
  public static IEnumerable<Func<IndependentDeployExchange>> WithoutGap() => All.Where(e => e.Gap is null).Select(e => (Func<IndependentDeployExchange>)(() => e));

  /// <summary>Exchanges that go wrong today.</summary>
  public static IEnumerable<Func<IndependentDeployExchange>> WithGap() => All.Where(e => e.Gap is not null).Select(e => (Func<IndependentDeployExchange>)(() => e));

  /// <summary>The name a test run shows.</summary>
  public override string ToString() => $"{Sender} to {Reader}, {Message}" + (Gap is null ? "" : $" [{Gap}]");

  // Stored and handed to the receptor exactly as sent.
  private static IndependentDeployExchange _whole(string sender, string reader, string message, string fields = "{}") =>
    _partlyRead(sender, reader, message, fields, fields);

  // Stored exactly as sent; the receptor gets the fields its build has (#3389).
  private static IndependentDeployExchange _partlyRead(string sender, string reader, string message, string sent, string read, string? gap = null) =>
    _received(sender, reader, message, sent, sent, discarded: null, "handled", _payload(read), gap);

  // Stored as sent, and refused when it is read to be handled, for now: it waits for the build that has its version.
  private static IndependentDeployExchange _held(string sender, string reader, string message, string sent, string reason) {
    var exchange = _received(sender, reader, message, sent, sent, discarded: null, "refused",
      $"Failed to deserialize message of type '{_storedType(sender, message)}': {reason}", gap: null);
    exchange.Result["waits"] = true;
    return exchange;
  }

  // Discarded on receive: no receptor is asked.
  private static IndependentDeployExchange _discarded(string sender, string reader, string message, string gap) =>
    _received(sender, reader, message, "{}", "{}", NO_LOCAL_CONSUMER, outcome: null, outcomeValue: null, gap);

  private static IndependentDeployExchange _received(
      string sender, string reader, string message, string sent, string stored, string? discarded, string? outcome, JsonNode? outcomeValue, string? gap) {
    var result = new JsonObject {
      ["message"] = message,
      ["sent"] = _payload(sent),
      ["storedType"] = _storedType(sender, message),
      ["storedPayload"] = _payload(stored),
      ["discarded"] = discarded,
    };
    if (outcome is not null) {
      result[outcome] = outcomeValue;
    }
    return new IndependentDeployExchange(sender, reader, message, result, gap);
  }

  private static JsonObject _payload(string fields) {
    var payload = JsonNode.Parse(fields)!.AsObject();
    payload["OrderId"] = "01900000-0000-7000-8000-000000000001";
    return payload;
  }

  // The sender's own name for the type, its assembly version included.
  private static string _storedType(string sender, string message) =>
    $"Whizbang.IndependentDeploy.Contracts.{message}, Whizbang.IndependentDeploy.Contracts, "
    + $"Version={(sender == E ? 1 : 2)}.0.0.0, Culture=neutral, PublicKeyToken=dd80cf49327fa59f";
}
