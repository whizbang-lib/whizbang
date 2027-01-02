// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>#3373: what a local type can read of another service's message, rule by rule.</summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/ContractCompatibility.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class ContractCompatibilityTests {
  [Test]
  public async Task MembersTheReaderDoesNotDeclare_DoNotMatterAsync() {
    await Assert.That(_problems([new("Id", "guid", Required: true)],
      [new("Id", "guid", Required: true), new("Total", "decimal"), new("Email", "string", Protected: "personal")])).IsEqualTo("");
  }

  [Test]
  public async Task AMissingMember_MattersOnlyWhenItIsRequiredAsync() {
    await Assert.That(_problems([new("Note", "string", Nullable: true), new("Count", "int")], [])).IsEqualTo("");
    await Assert.That(_problems([new("Id", "guid", Required: true)], [])).IsEqualTo("it requires 'Id', which the message doesn't have");
  }

  [Test]
  public async Task ARequiredMemberTheSenderMayLeaveNull_IsAProblemAsync() {
    await Assert.That(_problems([new("Note", "string", Required: true)], [new("Note", "string", Nullable: true)]))
      .IsEqualTo("it requires 'Note', which the message may leave out");
    await Assert.That(_problems([new("Note", "string", Nullable: true)], [new("Note", "string", Required: true)])).IsEqualTo("");
  }

  [Test]
  // The same, and what holds it without loss.
  [Arguments("guid", "guid", true)]
  [Arguments("id", "guid", true)]
  [Arguments("guid", "id", true)]
  [Arguments("long", "int", true)]
  [Arguments("decimal", "long", true)]
  [Arguments("double", "float", true)]
  [Arguments("json", "{Any}", true)]
  [Arguments("object", "list<int>", true)]
  [Arguments("set<int>", "list<int>", true)]
  [Arguments("list<long>", "list<int>", true)]
  [Arguments("list<int?>", "list<int>", true)]
  [Arguments("map<string, long>", "map<string, int>", true)]
  // What would lose something, or fail to read.
  [Arguments("int", "long", false)]
  [Arguments("int", "decimal", false)]
  [Arguments("long", "double", false)]
  [Arguments("guid", "string", false)]
  [Arguments("string", "guid", false)]
  [Arguments("string", "int", false)]
  [Arguments("list<int>", "int", false)]
  [Arguments("list<int>", "list<int?>", false)]
  [Arguments("map<string, int>", "map<guid, int>", false)]
  [Arguments("map<string, int>", "list<int>", false)]
  [Arguments("datetime", "datetimeoffset", false)]
  [Arguments("converter<A.B>", "converter<A.C>", false)]
  public async Task AMembersType_HasToHoldWhatIsSentAsync(string reader, string sender, bool holds) {
    ContractType any = new("Any", "object", [], []);
    var problems = string.Join("; ", ContractCompatibility.Problems(new("event", [new("X", reader)], []), new("event", [new("X", sender)], [any])));

    await Assert.That(problems).IsEqualTo(holds ? "" : $"'X' is {reader} here, and the message has {sender.Replace("{", "").Replace("}", "")}");
  }

  [Test]
  public async Task ANestedType_IsReadByTheSameRules_WhateverItIsCalledAsync() {
    var reader = new MessageContractShape("event", [new("Lines", "list<{Mine.Line}>")],
      [new("Mine.Line", "object", [new("Next", "{Mine.Line}", Nullable: true), new("Sku", "string", Required: true)], [])]);
    MessageContractShape sender(string sku) => new("event", [new("Lines", "list<{Sales.Item}>")],
      [new("Sales.Item", "object", [new("Next", "{Sales.Item}", Nullable: true), new("Price", "decimal"), new(sku, "string", Required: true)], [])]);

    await Assert.That(string.Join("; ", ContractCompatibility.Problems(reader, sender("Sku")))).IsEqualTo("");
    await Assert.That(string.Join("; ", ContractCompatibility.Problems(reader, sender("Code")))).IsEqualTo("it requires 'Lines.Sku', which the message doesn't have");
  }

  [Test]
  public async Task AnEnum_HasToKnowEveryMemberThatCanBeSentAsync() {
    await Assert.That(_enums(["Open=0", "Paid=1", "Sent=2"], ["Open=0", "Paid=1"])).IsEqualTo("");
    await Assert.That(_enums(["Open=0"], ["Open=0", "Paid=1"])).IsEqualTo("'X' doesn't know Paid=1");
    await Assert.That(_enums(["Open=0", "Paid=2"], ["Open=0", "Paid=1"])).IsEqualTo("'X' doesn't know Paid=1");
  }

  [Test]
  public async Task AVariantTheReaderDoesNotKnow_IsAProblemAsync() {
    MessageContractShape shape(params string[] values) => new("event", [new("X", "{Shape}")],
      [new("One", "object", [], []), new("Shape", "object", [], [], null, [.. values.Select(static v => new ContractVariant(v, "{One}"))])]);

    await Assert.That(string.Join("; ", ContractCompatibility.Problems(shape("Circle", "Square"), shape("Circle")))).IsEqualTo("");
    await Assert.That(string.Join("; ", ContractCompatibility.Problems(shape("Circle"), shape("Circle", "Square")))).IsEqualTo("'X' doesn't know 'Square'");
  }

  [Test]
  public async Task AReaderWithoutVariants_KnowsNoneOfTheSendersAsync() {
    ContractType one = new("One", "object", [], []);
    var plain = new MessageContractShape("event", [new("X", "{Shape}")], [new("Shape", "object", [], [])]);
    var varied = new MessageContractShape("event", [new("X", "{Shape}")], [one, new("Shape", "object", [], [], null, [new("Circle", "{One}")])]);

    await Assert.That(string.Join("; ", ContractCompatibility.Problems(plain, varied))).IsEqualTo("'X' doesn't know 'Circle'");
    await Assert.That(string.Join("; ", ContractCompatibility.Problems(varied, plain))).IsEqualTo("").Because("a sender without variants sends none");
  }

  [Test]
  public async Task ANestedTypeOfAnotherKind_OrWrittenByAnotherConverter_IsAProblemAsync() {
    static string between(ContractType mine, ContractType theirs) => string.Join("; ", ContractCompatibility.Problems(
      new("event", [new("X", "{A}")], [mine]), new("event", [new("X", "{B}")], [theirs])));

    // Said once for the type: what is inside two kinds of thing can't be compared.
    await Assert.That(between(new("A", "enum", [], ["Open=0"]), new("B", "object", [new("Sku", "string", Required: true)], [])))
      .IsEqualTo("'X' is an enum here, and the message has an object");
    await Assert.That(between(new("A", "object", [new("Sku", "string", Required: true)], []), new("B", "enum", [], ["Open=0"])))
      .IsEqualTo("'X' is an object here, and the message has an enum");
    await Assert.That(between(new("A", "converter", [], [], "Mine.MoneyConverter"), new("B", "converter", [], [], "Sales.MoneyConverter")))
      .IsEqualTo("'X' is a converter written by Mine.MoneyConverter here, and the message has a converter written by Sales.MoneyConverter");
    await Assert.That(between(new("A", "converter", [], [], "Shared.MoneyConverter"), new("B", "converter", [], [], "Shared.MoneyConverter"))).IsEqualTo("");
  }

  [Test]
  public async Task ATypeWithoutAName_IsComparedLikeAnyOtherAsync() {
    await Assert.That(_problems([new("X", "")], [new("X", "")])).IsEqualTo("");
    await Assert.That(_problems([new("X", "")], [new("X", "int")])).IsEqualTo("'X' is  here, and the message has int");
  }

  [Test]
  public async Task AProtectedMember_HasToStayProtectedTheSameWayAsync() {
    ContractField plain = new("Email", "string");
    ContractField personal = new("Email", "string", Protected: "personal");

    await Assert.That(_problems([personal], [personal])).IsEqualTo("");
    await Assert.That(_problems([plain], [personal])).IsEqualTo("'Email' is protected as personal in the message, and not here");
    await Assert.That(_problems([personal], [plain])).IsEqualTo("'Email' is protected as personal here, and not in the message");
    await Assert.That(_problems([personal], [new("Email", "string", Protected: "health")])).IsEqualTo("'Email' is protected as health in the message, and as personal here");
  }

  [Test]
  public async Task TheStreamId_HasToBeTheSameMemberAsync() {
    ContractField id = new("CartId", "guid", StreamId: true);

    await Assert.That(_problems([id], [id])).IsEqualTo("");
    await Assert.That(_problems([new("CartId", "guid")], [id])).IsEqualTo("").Because("a reader that needs no stream has nothing to line up");
    await Assert.That(_problems([new("CartId", "guid"), new("BuyerId", "guid", StreamId: true)], [new("BuyerId", "guid"), id]))
      .IsEqualTo("its stream id is 'BuyerId', and the message's is 'CartId'");
  }

  [Test]
  public async Task AnEventIsNotACommandAsync() {
    await Assert.That(string.Join("; ", ContractCompatibility.Problems(new("event", [], []), new("command", [], [])))).IsEqualTo("it is an event, and the message is a command");
  }

  private static string _problems(ContractField[] reader, ContractField[] sender) =>
    string.Join("; ", ContractCompatibility.Problems(new("event", reader, []), new("event", sender, [])));

  private static string _enums(string[] reader, string[] sender) => string.Join("; ", ContractCompatibility.Problems(
    new("event", [new("X", "{A}")], [new("A", "enum", [], reader)]), new("event", [new("X", "{B}")], [new("B", "enum", [], sender)])));
}
