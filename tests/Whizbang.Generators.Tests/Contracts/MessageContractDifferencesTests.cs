// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>The words a build error uses for a change: it names the member, and the path to it when it is nested.</summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractDifferences.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractDifferencesTests {
  private static readonly ContractField _total = new("Total", "decimal");

  [Test]
  public async Task AMemberAddedRemovedOrRetyped_IsNamedAsync() {
    await Assert.That(_between([_total], [_total, new("Coupon", "string")])).IsEqualTo("added 'Coupon' (string)");
    await Assert.That(_between([_total, new("Coupon", "string")], [_total])).IsEqualTo("removed 'Coupon' (string)");
    await Assert.That(_between([_total], [new("Total", "double")])).IsEqualTo("'Total' was decimal and is double");
  }

  [Test]
  public async Task EveryOtherThingAboutAMember_IsNamedAsync() {
    await Assert.That(_between([_total], [new("Total", "decimal", Required: true)])).IsEqualTo("'Total' is now required");
    await Assert.That(_between([new("Total", "decimal", Required: true)], [_total])).IsEqualTo("'Total' is no longer required");
    await Assert.That(_between([_total], [new("Total", "decimal", Nullable: true)])).IsEqualTo("'Total' may now be null");
    await Assert.That(_between([new("Total", "decimal", Nullable: true)], [_total])).IsEqualTo("'Total' may no longer be null");
    await Assert.That(_between([_total], [new("Total", "decimal", Default: "5")])).IsEqualTo("'Total' defaulted to nothing and defaults to 5");
    await Assert.That(_between([new("Total", "decimal", Default: "5")], [new("Total", "decimal", Default: "6")])).IsEqualTo("'Total' defaulted to 5 and defaults to 6");
    await Assert.That(_between([_total], [new("Total", "decimal", StreamId: true)])).IsEqualTo("'Total' is now the stream id");
    await Assert.That(_between([new("Total", "decimal", StreamId: true)], [_total])).IsEqualTo("'Total' is no longer the stream id");
    await Assert.That(_between([_total], [new("Total", "decimal", Protected: "personal")])).IsEqualTo("'Total' was protected as nothing and is protected as personal");
    await Assert.That(_between([new("Total", "decimal", Ignored: "WhenWritingNull")], [_total])).IsEqualTo("'Total' was left out WhenWritingNull and is left out never");
  }

  /// <summary>
  /// A member renamed inside a carried type looks like one gone and one added. Locked as that, every older message would lose
  /// the value, so the error says how to keep it. A message's own member has [InVersions] for it.
  /// </summary>
  [Test]
  public async Task AMemberPerhapsRenamedInsideACarriedType_SaysHowToKeepItsValueAsync() {
    static MessageContractShape carrying(params ContractField[] fields) => new("event", [new("Home", "{Address}")], [new("Address", "object", fields, [])]);

    await Assert.That(string.Join("; ", MessageContractDifferences.Between(carrying(new ContractField("Street", "string")), carrying(new ContractField("Line", "string")))))
      .IsEqualTo("added 'Home.Line' (string); removed 'Home.Street' (string). If it is 'Home.Line' now, mark that [FormerName(\"Street\")] so older messages keep its value");
    await Assert.That(string.Join("; ", MessageContractDifferences.Between(carrying(new ContractField("Street", "string")), carrying(new ContractField("Line", "string", Formerly: "Street")))))
      .IsEqualTo("'Home.Street' is called 'Home.Line' now");
    await Assert.That(string.Join("; ", MessageContractDifferences.Between(carrying(new ContractField("Line", "string", Formerly: "Street")), carrying(new ContractField("Line", "string")))))
      .IsEqualTo("'Home.Line' was also read as Street and is also read as nothing");
  }

  [Test]
  public async Task AFormerName_IsARenameOnlyOfAMemberThatIsGoneAsync() {
    static string between(ContractField[] before, ContractField[] after) => string.Join("; ", MessageContractDifferences.Between(
      new("event", [new("Home", "{Address}")], [new("Address", "object", before, [])]),
      new("event", [new("Home", "{Address}")], [new("Address", "object", after, [])])));
    ContractField street = new("Street", "string");

    await Assert.That(between([street], [new("Line", "string", Formerly: "Zip"), street]))
      .IsEqualTo("added 'Home.Line' (string)").Because("no member was ever called Zip");
    await Assert.That(between([street], [new("Line", "string", Formerly: "Street"), street]))
      .IsEqualTo("added 'Home.Line' (string)").Because("Street is still there under its own name");
    await Assert.That(between([street], [new("Line", "string", Formerly: "Road, Street")]))
      .IsEqualTo("'Home.Street' is called 'Home.Line' now").Because("the first of its former names that is gone is the one it had");
  }

  [Test]
  public async Task AChangeInsideANestedType_IsNamedByItsPath_OnceAsync() {
    // The type renames as well, which is no change, and it is recursive.
    var before = new MessageContractShape("event", [new("Home", "{A.Address}"), new("Work", "{A.Address}")],
      [new("A.Address", "object", [new("Next", "list<{A.Address}>"), new("Zip", "string")], [])]);
    var after = new MessageContractShape("event", [new("Home", "{B.Place}"), new("Work", "{B.Place}")],
      [new("B.Place", "object", [new("Next", "list<{B.Place}>"), new("Zip", "int")], [])]);

    await Assert.That(string.Join("; ", MessageContractDifferences.Between(before, after))).IsEqualTo("'Home.Zip' was string and is int");
  }

  [Test]
  public async Task EnumMembersVariantsKindsAndConverters_AreNamedAsync() {
    await Assert.That(_types(new("S", "enum", [], ["Open=0", "Paid=1"]), new("S", "enum", [], ["Open=0", "Paid=2"])))
      .IsEqualTo("'It' lost Paid=1; 'It' gained Paid=2");
    await Assert.That(_types(new("S", "enum", [], ["Open=0"]), new("S", "object", [], []))).IsEqualTo("'It' was an enum and is an object");
    await Assert.That(_types(new("S", "converter", [], [], "A"), new("S", "converter", [], [], "B")))
      .IsEqualTo("'It' was written by A and is written by B");
    await Assert.That(_types(new("S", "object", [], []), new("S", "converter", [], [], "B")))
      .IsEqualTo("'It' was an object and is a converter; 'It' was written by nothing and is written by B");
  }

  [Test]
  public async Task AVariantStoredUnderAnotherValue_IsNamedByTheValueAsync() {
    ContractType circle = new("Circle", "object", [], []);
    var before = new MessageContractShape("event", [new("It", "{Shape}")],
      [circle, new("Shape", "object", [], [], null, [new("Circle", "{Circle}")])]);
    var after = new MessageContractShape("event", [new("It", "{Shape}")],
      [circle, new("Shape", "object", [], [], null, [new("App.Circle", "{Circle}")])]);

    await Assert.That(string.Join("; ", MessageContractDifferences.Between(before, after)))
      .IsEqualTo("'It' can no longer be a 'Circle'; 'It' can now be a 'App.Circle'");
  }

  [Test]
  public async Task AnEventThatBecameACommand_IsNamedAsync() {
    await Assert.That(string.Join("; ", MessageContractDifferences.Between(new("event", [], []), new("command", [], []))))
      .IsEqualTo("it was an event and is a command");
  }

  [Test]
  public async Task TheSameShape_HasNoDifferencesAsync() {
    await Assert.That(_between([_total], [new("Total", "decimal")])).IsEqualTo("");
  }

  private static string _between(ContractField[] before, ContractField[] after) =>
    string.Join("; ", MessageContractDifferences.Between(new("event", before, []), new("event", after, [])));

  private static string _types(ContractType before, ContractType after) =>
    string.Join("; ", MessageContractDifferences.Between(
      new("event", [new("It", "{S}")], [before]), new("event", [new("It", "{S}")], [after])));
}
