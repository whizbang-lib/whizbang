// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>
/// The message contract lock file: the same bytes everywhere, everything the shape holds, and a damaged file that is
/// named as one. Scenario rows B7, C5, C6, C12 and G3 of message contract locking.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractLock.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractLockTests {
  private static readonly MessageContractLock _cart = _locked(
    ["Promotions need to know which \"coupon\" was used", "A second reason: naïve, 日本 & <b>"],
    new MessageContractShape("event",
      [
        new("Art", "{Domain.Shape}", Nullable: true),
        new("CartId", "guid", Required: true, StreamId: true),
        new("Email", "string", Nullable: true, Protected: "personal/marketing"),
        new("Lines", "list<{Domain.Line}?>", Default: "[ ]"),
        new("Status", "{Domain.Status}", Ignored: "WhenWritingDefault"),
      ],
      [
        new("Domain.Line", "object", [new("Name", "string", Default: "\"\\\\ \\\"\"")], []),
        new("Domain.Money", "converter", [], [], "Domain.MoneyConverter"),
        new("Domain.Status", "enum", [], ["Open=0", "Paid=1"]),
        new("Domain.Shape", "object", [], [], null, [new("Circle", "{Domain.Line}"), new("Square", "{Domain.Money}")]),
      ]));

  private static readonly MessageContractShape _small = new("event",
    [new("CartId", "guid", Required: true, StreamId: true), new("Status", "{Domain.Status}")],
    [new("Domain.Status", "enum", [], ["Open=0"])]);

  [Test]
  public async Task TheFile_HasOneLinePerMember_AndLeavesOutWhatIsNotSoAsync() {
    var text = _locked(["Coupons"], _small).ToJson();

    await Assert.That(text).IsEqualTo("""
        {
          "format": 1,
          "message": "Domain.Events.CartCreated",
          "version": 2,
          "type": "Domain.Events.BasketCreated",
          "pinnedId": "6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10",
          "kind": "event",
          "reasons": [
            "Coupons"
          ],
          "fields": [
            { "name": "CartId", "type": "guid", "required": true, "streamId": true },
            { "name": "Status", "type": "{Domain.Status}" }
          ],
          "types": [
            {
              "name": "Domain.Status",
              "kind": "enum",
              "members": [
                "Open=0"
              ]
            }
          ],
          "hash": "HASH"
        }

        """.ReplaceLineEndings("\n").Replace("HASH", _small.Hash));
  }

  [Test]
  public async Task TheFile_ReadsBackAsWhatWasLockedAsync() {
    var read = MessageContractLock.Parse(_cart.ToJson(), out var problem);

    await Assert.That(problem).IsEqualTo(ContractLockProblem.None);
    await Assert.That(read).IsEqualTo(_cart);
    await Assert.That(read!.ToJson()).IsEqualTo(_cart.ToJson());
  }

  [Test]
  public async Task ItsNotes_AreWrittenAndReadBack_AndAreNoPartOfTheHashAsync() {
    var noted = new MessageContractShape("event",
      [new("CartId", "guid", Required: true, StreamId: true, Member: "Id", Attributes: ["Whizbang.Core.SupersedingKey", "Whizbang.Core.Tag(Of = \"a\")"]), _small.Fields[1]],
      _small.Types, ["Whizbang.Core.Superseding"]);
    var text = _locked(["Coupons"], noted).ToJson();

    await Assert.That(noted.Hash).IsEqualTo(_small.Hash);
    await Assert.That(text).Contains("""
          "attributes": [
            "Whizbang.Core.Superseding"
          ],
        """.ReplaceLineEndings("\n"));
    await Assert.That(text).Contains("""{ "name": "CartId", "type": "guid", "required": true, "streamId": true, "member": "Id", "attributes": ["Whizbang.Core.SupersedingKey", "Whizbang.Core.Tag(Of = \"a\")"] }""".Replace("\"a\")\"", "\\\"a\\\")\""));
    await Assert.That(MessageContractLock.Parse(text, out _)).IsEqualTo(_locked(["Coupons"], noted));
  }

  [Test]
  public async Task AnEmptyListOfNotesOrVariants_ReadsAsOneWithNothingInIt_AndIsNoChangeAsync() {
    var text = _locked(["Coupons"], _small).ToJson()
      .Replace("  \"kind\": \"event\",\n", "  \"kind\": \"event\",\n  \"attributes\": [],\n")
      .Replace("\"name\": \"Status\", ", "\"name\": \"Status\", \"attributes\": [], ")
      .Replace("      \"kind\": \"enum\",\n", "      \"kind\": \"enum\",\n      \"variants\": [],\n");
    await Assert.That(text.Split("\"attributes\": []").Length).IsEqualTo(3);
    await Assert.That(text).Contains("\"variants\": []");

    var read = MessageContractLock.Parse(text, out var problem);

    await Assert.That(problem).IsEqualTo(ContractLockProblem.None);
    await Assert.That(read!.Shape.Hash).IsEqualTo(_small.Hash);
    await Assert.That(read.Shape.Attributes!.Length).IsEqualTo(0);
    await Assert.That(read.Shape.Fields[1].Attributes!.Length).IsEqualTo(0);
    await Assert.That(read.Shape.Types[0].Variants!.Length).IsEqualTo(0);
  }

  [Test]
  public async Task AVariant_IsOneLineWithTheValueItIsStoredWithAsync() {
    await Assert.That(_cart.ToJson()).Contains("""
              "variants": [
                { "$type": "Circle", "type": "{Domain.Line}" },
                { "$type": "Square", "type": "{Domain.Money}" }
              ]
        """.ReplaceLineEndings("\n"));
  }

  [Test]
  public async Task AVersionOneWithNothingOptional_ReadsBackTooAsync() {
    var plain = new MessageContractLock("ping", 1, "Domain.Ping", null, [], new MessageContractShape("command", [], []));

    var read = MessageContractLock.Parse(plain.ToJson(), out var problem);

    await Assert.That(problem).IsEqualTo(ContractLockProblem.None);
    await Assert.That(read).IsEqualTo(plain);
    await Assert.That(plain.ToJson()).DoesNotContain("pinnedId");
  }

  [Test]
  public async Task TheFile_NeverHoldsACarriageReturn_AndEndsWithOneNewlineAsync() {
    // B7: the same bytes from Windows, macOS and Linux.
    await Assert.That(_cart.ToJson()).DoesNotContain("\r");
    await Assert.That(_cart.ToJson()).EndsWith("}\n");
  }

  [Test]
  public async Task LineEndingsAndAFormatter_DoNotChangeWhatItSaysAsync() {
    // C12: content is what counts, not the bytes around it.
    var windows = "\uFEFF" + _cart.ToJson().Replace("\n", "\r\n");
    var minified = System.Text.Json.Nodes.JsonNode.Parse(_cart.ToJson())!.ToJsonString();

    await Assert.That(MessageContractLock.Parse(windows, out _)).IsEqualTo(_cart);
    await Assert.That(MessageContractLock.Parse(minified, out _)).IsEqualTo(_cart);
  }

  [Test]
  [Arguments("", ContractLockProblem.Empty)]
  [Arguments(" \r\n\t", ContractLockProblem.Empty)]
  [Arguments("{", ContractLockProblem.Malformed)]
  [Arguments("[]", ContractLockProblem.Malformed)]
  [Arguments("null", ContractLockProblem.Malformed)]
  [Arguments("{}", ContractLockProblem.Malformed)]
  [Arguments("not json", ContractLockProblem.Malformed)]
  [Arguments("""{ "format": "1" }""", ContractLockProblem.Malformed)]
  [Arguments("""{ "format": 2, "shape": "something this version has never seen" }""", ContractLockProblem.NewerFormat)]
  public async Task AFileThatCannotBeUsed_SaysWhyAsync(string text, ContractLockProblem expected) {
    await Assert.That(MessageContractLock.Parse(text, out var problem)).IsNull();
    await Assert.That(problem).IsEqualTo(expected);
  }

  [Test]
  public async Task AGitConflict_IsNamedAsOneAsync() {
    var text = _cart.ToJson().Replace("  \"version\": 2,\n", "<<<<<<< HEAD\n  \"version\": 2,\n=======\n  \"version\": 3,\n>>>>>>> topic\n");

    await Assert.That(MessageContractLock.Parse(text, out var problem)).IsNull();
    await Assert.That(problem).IsEqualTo(ContractLockProblem.Conflict);
  }

  [Test]
  public async Task AReasonThatQuotesAConflictMarker_IsNotAConflictAsync() {
    var quoting = _locked(["The old name was <<<<<<< HEAD"], _small);

    await Assert.That(MessageContractLock.Parse(quoting.ToJson(), out var problem)).IsEqualTo(quoting);
    await Assert.That(problem).IsEqualTo(ContractLockProblem.None);
  }

  [Test]
  [Arguments("\"type\": \"guid\", \"required\": true", "\"type\": \"guid\"")]
  [Arguments("\"Paid=1\"", "\"Paid=2\"")]
  [Arguments("\"$type\": \"Circle\"", "\"$type\": \"Domain.Circle\"")]
  [Arguments("\"kind\": \"event\"", "\"kind\": \"command\"")]
  public async Task AShapeEditedByHand_IsRefusedAsync(string before, string after) {
    await Assert.That(_cart.ToJson()).Contains(before);

    await Assert.That(MessageContractLock.Parse(_cart.ToJson().Replace(before, after), out var problem)).IsNull();
    await Assert.That(problem).IsEqualTo(ContractLockProblem.Edited);
  }

  [Test]
  [Arguments("  \"message\": \"Domain.Events.CartCreated\",\n", "")]
  [Arguments("\"message\": \"Domain.Events.CartCreated\"", "\"message\": \" \"")]
  [Arguments("  \"version\": 2,\n", "")]
  [Arguments("\"version\": 2", "\"version\": 0")]
  [Arguments("\"version\": 2", "\"version\": 2.5")]
  [Arguments("\"version\": 2", "\"version\": \"2\"")]
  [Arguments("  \"type\": \"Domain.Events.BasketCreated\",\n", "")]
  [Arguments("\"pinnedId\": \"6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10\"", "\"pinnedId\": 5")]
  [Arguments("  \"kind\": \"event\",\n", "")]
  [Arguments("\"reasons\": [", "\"reason\": [")]
  [Arguments("\"fields\": [\n    {", "\"fields\": [\n    5, {")]
  [Arguments("\"fields\": [", "\"fields\": {}, \"was\": [")]
  [Arguments("\"reasons\": [", "\"reasons\": \"Coupons\", \"were\": [")]
  [Arguments("\"required\": true", "\"required\": \"true\"")]
  [Arguments("\"Open=0\"", "null")]
  [Arguments("\"name\": \"CartId\", ", "")]
  [Arguments("list<{Domain.Line}?>", "list<{Domain.Nowhere}?>")]
  [Arguments("\"name\": \"Domain.Line\"", "\"name\": \"Domain.Money\"")]
  [Arguments("  \"hash\": ", "  \"sum\": ")]
  [Arguments("\"$type\": \"Circle\", ", "")]
  [Arguments("\"type\": \"{Domain.Status}\"", "\"type\": \"string\"")]
  [Arguments("\"type\": \"{Domain.Money}\"", "\"type\": \"{Domain.Nowhere}\"")]
  public async Task AMissingOrWrongPart_IsMalformedAsync(string before, string after) {
    var text = _cart.ToJson();
    await Assert.That(text).Contains(before);
    var at = text.IndexOf(before, StringComparison.Ordinal);

    await Assert.That(MessageContractLock.Parse(text[..at] + after + text[(at + before.Length)..], out var problem)).IsNull();
    await Assert.That(problem).IsEqualTo(ContractLockProblem.Malformed);
  }

  private static MessageContractLock _locked(string[] reasons, MessageContractShape shape) =>
    new("Domain.Events.CartCreated", 2, "Domain.Events.BasketCreated", "6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10", reasons, shape);
}
