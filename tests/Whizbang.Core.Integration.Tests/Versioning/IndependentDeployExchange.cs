// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Whizbang.Core.Integration.Tests.Versioning;

/// <summary>What one build makes of one message another build sent, today.</summary>
/// <param name="Sender">The build that sent it.</param>
/// <param name="Reader">The build that received it.</param>
/// <param name="Message">The message type's name in the sender's build.</param>
/// <param name="Result">The whole result the reading process writes for it.</param>
/// <param name="Gap">What is wrong with that result, starting with the issues that will change it; null when nothing is.</param>
public sealed record IndependentDeployExchange(string Sender, string Reader, string Message, JsonObject Result, string? Gap = null) {
  private const string STORED_PAYLOAD = "#3371";
  private const string VERSIONS = "#3372";
  private const string UNKNOWN_MESSAGE = "#3375";
  private const string NO_LOCAL_CONSUMER = "no_local_consumer";
  private const string E = IndependentDeployHosts.EARLIER;
  private const string L = IndependentDeployHosts.LATER;

  private const string TRANSFER = """{"Payment":{"$type":"TransferPayment","Reference":"T1"}}""";
  private const string CARD = """{"Payment":{"$type":"CardPayment","LastFour":"4242"}}""";
  private const string STREET_ONLY = """{"ShipTo":{"Street":"Main"}}""";
  private const string UNIT = """{"ShipTo":{"Street":"Main","Unit":"4B"}}""";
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
    _whole(L, L, "RequiredFieldRemoved"),
    _whole(L, L, "FieldRenamed", """{"BuyerName":"Ada"}"""),
    _whole(L, L, "FieldTypeChanged", """{"Quantity":"12"}"""),
    _whole(L, L, "FieldWidened", """{"Amount":1.5}"""),
    _whole(L, L, "EnumMemberAdded", """{"Status":1}"""),
    _whole(L, L, "NestedFieldRenamed", UNIT),
    _whole(L, L, "DerivedTypeAdded", TRANSFER),
    _whole(L, L, "CommandOptionalFieldAdded", """{"Note":"later"}"""),
    _whole(L, L, "MessageAdded"),
    _whole(L, L, "MessageAfterRename"),

    // A service that was not deployed sends to one that was.
    _whole(E, L, "Unchanged", """{"Customer":"Ada"}"""),
    _whole(E, L, "OptionalFieldAdded"),
    _whole(E, L, "RequiredFieldAdded") with {
      Gap = $"{VERSIONS}: the required Region was never sent, and the receptor gets it as null without a word",
    },
    _reduced(E, L, "RequiredFieldRemoved", """{"LegacyCode":"L1"}""", "{}",
      $"{STORED_PAYLOAD}: the stored payload loses LegacyCode, which the reader does not have"),
    _reduced(E, L, "FieldRenamed", """{"CustomerName":"Ada"}""", "{}",
      $"{STORED_PAYLOAD}, {VERSIONS}: the stored payload loses CustomerName, and the receptor gets BuyerName as null"),
    _refused(E, L, "FieldTypeChanged", """{"Quantity":12}""",
      "The JSON value could not be converted to System.String. Path: $.Quantity | LineNumber: 0 | BytePositionInLine: 14.",
      $"{VERSIONS}: a number that became text is refused"),
    _whole(E, L, "FieldWidened", """{"Amount":2}"""),
    _whole(E, L, "EnumMemberAdded", """{"Status":0}"""),
    _reduced(E, L, "NestedFieldRenamed", SUITE, STREET_ONLY,
      $"{STORED_PAYLOAD}, {VERSIONS}: the stored payload loses ShipTo.Suite, and the receptor gets ShipTo.Unit as null"),
    _whole(E, L, "DerivedTypeAdded", CARD),
    _whole(E, L, "CommandOptionalFieldAdded"),
    _discarded(E, L, "MessageBeforeRename",
      $"{VERSIONS}: discarded under its former name, though the reader has the pin and the committed former name"),

    // A service that was deployed sends to one that was not.
    _whole(L, E, "Unchanged", """{"Customer":"Ada"}"""),
    _reduced(L, E, "OptionalFieldAdded", """{"Note":"later"}""", "{}",
      $"{STORED_PAYLOAD}: the stored payload loses Note, which the reader does not have"),
    _reduced(L, E, "RequiredFieldAdded", """{"Region":"north"}""", "{}",
      $"{STORED_PAYLOAD}: the stored payload loses Region, which the reader does not have"),
    _whole(L, E, "RequiredFieldRemoved") with {
      Gap = $"{VERSIONS}: the required LegacyCode was never sent, and the receptor gets it as null without a word",
    },
    _reduced(L, E, "FieldRenamed", """{"BuyerName":"Ada"}""", "{}",
      $"{STORED_PAYLOAD}, {VERSIONS}: the stored payload loses BuyerName, and the receptor gets CustomerName as null"),
    _refused(L, E, "FieldTypeChanged", """{"Quantity":"12"}""",
      "The JSON value could not be converted to System.Int32. Path: $.Quantity | LineNumber: 0 | BytePositionInLine: 16.",
      $"{VERSIONS}: text that was a number is refused"),
    _refused(L, E, "FieldWidened", """{"Amount":1.5}""",
      "The JSON value could not be converted to System.Int32. Path: $.Amount | LineNumber: 0 | BytePositionInLine: 13.",
      $"{VERSIONS}: a decimal is refused where the reader has a whole number"),
    _whole(L, E, "EnumMemberAdded", """{"Status":1}""") with {
      Gap = $"{VERSIONS}: the receptor gets a status its build has no member for, without a word",
    },
    _reduced(L, E, "NestedFieldRenamed", UNIT, STREET_ONLY,
      $"{STORED_PAYLOAD}, {VERSIONS}: the stored payload loses ShipTo.Unit, and the receptor gets ShipTo.Suite as null"),
    _refused(L, E, "DerivedTypeAdded", TRANSFER,
      "Read unrecognized type discriminator id 'TransferPayment'. Path: $.Payment | LineNumber: 0 | BytePositionInLine: 50.",
      $"{VERSIONS}: a derived type the reader does not have is refused"),
    _reduced(L, E, "CommandOptionalFieldAdded", """{"Note":"later"}""", "{}",
      $"{STORED_PAYLOAD}: the stored payload loses Note, which the reader does not have"),
    _discarded(L, E, "MessageAdded", $"{UNKNOWN_MESSAGE}: a message type the reader does not have is discarded"),
    _discarded(L, E, "MessageAfterRename", $"{VERSIONS}: discarded under its new name, though both builds pin one id to it"),
  ];

  /// <summary>Exchanges that lose nothing.</summary>
  public static IEnumerable<Func<IndependentDeployExchange>> WithoutGap() => All.Where(e => e.Gap is null).Select(e => (Func<IndependentDeployExchange>)(() => e));

  /// <summary>Exchanges that go wrong today.</summary>
  public static IEnumerable<Func<IndependentDeployExchange>> WithGap() => All.Where(e => e.Gap is not null).Select(e => (Func<IndependentDeployExchange>)(() => e));

  /// <summary>The name a test run shows.</summary>
  public override string ToString() => $"{Sender} to {Reader}, {Message}" + (Gap is null ? "" : $" [{Gap}]");

  // Stored and handed to the receptor exactly as sent.
  private static IndependentDeployExchange _whole(string sender, string reader, string message, string fields = "{}") =>
    _reduced(sender, reader, message, fields, fields, gap: null);

  // Stored and handed to the receptor with fields missing.
  private static IndependentDeployExchange _reduced(string sender, string reader, string message, string sent, string received, string? gap) =>
    _received(sender, reader, message, sent, received, discarded: null, "handled", _payload(received), gap);

  // Stored as sent, then refused when it is read to be handled, which dead-letters it.
  private static IndependentDeployExchange _refused(string sender, string reader, string message, string sent, string reason, string gap) =>
    _received(sender, reader, message, sent, sent, discarded: null, "refused",
      $"Failed to deserialize message of type '{_storedType(sender, message)}': {reason}", gap);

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
