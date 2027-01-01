// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Analyzers;

/// <summary>
/// One class that describes every version of its message with <c>[InVersions]</c>. Each older version is compared with a lock
/// made from the class as it was written then, so the class can't drift from its own history. Rows A8, A9, A10, D2 and D6.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MemberVersions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Analyzers/MessageContractAnalyzer.cs</code-under-test>
[Category("Analyzers")]
[Category("MessageContracts")]
public class MessageContractFieldVersionTests {
  private const string VERSION_1 = "public record Cart : IEvent { public required string CustomerName { get; init; } public decimal Total { get; init; } }";

  // Version 2 adds a field.
  private const string VERSION_2 = """
      public record Cart : IEvent {
        public required string CustomerName { get; init; }
        public decimal Total { get; init; }
        [InVersions(From = 2, Reason = "Coupons")] public string? Coupon { get; init; }
      }
      """;

  // Version 3 removes one, and version 4 renames one.
  private const string VERSION_4 = """
      public record Cart : IEvent {
        [InVersions(From = 1, Through = 3, Name = "CustomerName", Reason = "A buyer may not be a customer")] public required string BuyerName { get; init; }
        [InVersions(Through = 2, Reason = "Pricing calculates totals")] public decimal Total { get; init; }
        [InVersions(From = 2, Reason = "Coupons")] public string? Coupon { get; init; }
      }
      """;

  private const string AS_IT_WAS_IN_2 = "public record Cart : IEvent { public required string CustomerName { get; init; } public decimal Total { get; init; } public string? Coupon { get; init; } }";
  private const string AS_IT_WAS_IN_3 = "public record Cart : IEvent { public required string CustomerName { get; init; } public string? Coupon { get; init; } }";
  private const string AS_IT_WAS_IN_4 = "public record Cart : IEvent { public required string BuyerName { get; init; } public string? Coupon { get; init; } }";

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnAddedField_MakesTheNextVersion_AndTheOldOneStillMatchesAsync() {
    await Assert.That(_ids(await _runAsync(VERSION_2, _locked(VERSION_1, 1)))).IsEqualTo("WHIZ211 v2");
    await Assert.That(_ids(await _runAsync(VERSION_2, _locked(VERSION_1, 1), _locked(AS_IT_WAS_IN_2, 2)))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OneClass_MatchesEveryVersionItWentThroughAsync() {
    await Assert.That(_ids(await _runAsync(VERSION_4,
      _locked(VERSION_1, 1), _locked(AS_IT_WAS_IN_2, 2), _locked(AS_IT_WAS_IN_3, 3), _locked(AS_IT_WAS_IN_4, 4)))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AChangeThatAltersAnOlderVersion_IsFoundInThatVersionAsync() {
    // The field was added in version 2, and the attribute says 3.
    var wrong = VERSION_2.Replace("From = 2", "From = 3");

    await Assert.That(_ids(await _runAsync(wrong, _locked(VERSION_1, 1), _locked(AS_IT_WAS_IN_2, 2), _locked(AS_IT_WAS_IN_2, 3)))).IsEqualTo("WHIZ210 v2");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AVersionNothingMakes_IsSkippedAsync() {
    // A9: no field changes in version 2, so the next version is 2 and not 3.
    var skips = await _runAsync(VERSION_2.Replace("From = 2", "From = 3"), _locked(VERSION_1, 1));

    await Assert.That(_ids(skips)).IsEqualTo("WHIZ213 v3");
    await Assert.That(skips[0].GetMessage(CultureInfo.InvariantCulture)).Contains("the next version is 2");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AVersionInBetweenThatAnotherClassIs_IsThatClassesAsync() {
    var source = VERSION_2.Replace("From = 2", "From = 3") + "\n[SchemaVersion(typeof(Cart), 2, Reason = \"Buyers\")] public record CartV2 : IEvent;";

    await Assert.That(_ids(await _runAsync(source, _locked(VERSION_1, 1), _locked("public record Cart : IEvent;", 2), _locked(AS_IT_WAS_IN_2, 3)))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AFieldAddedWithoutTheAttribute_IsAChangeToEveryVersionAsync() {
    var forgot = VERSION_2.Replace("[InVersions(From = 2, Reason = \"Coupons\")] ", "");

    await Assert.That(_ids(await _runAsync(forgot, _locked(VERSION_1, 1)))).IsEqualTo("WHIZ210 v1");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockBuild_WritesEveryVersionStillMissing_WithTheReasonsOfEachAsync() {
    // A project that adopts locking late has the whole history in its attributes.
    var found = await _runAsync(VERSION_4, "new", _locked(VERSION_1, 1));
    var locks = found.Select(static d => MessageContractLock.Parse(_content(d), out _)!).ToArray();

    await Assert.That(locks.Select(static l => $"{l.Message} v{l.Version}: {string.Join(", ", l.Reasons)}").ToArray()).IsEquivalentTo([
      "TestApp.Cart v2: Coupons", "TestApp.Cart v3: Pricing calculates totals", "TestApp.Cart v4: A buyer may not be a customer"]);
    await Assert.That(locks.Single(static l => l.Version == 3).Shape.Hash)
      .IsEqualTo(MessageContractLock.Parse(_locked(AS_IT_WAS_IN_3, 3).Text!, out _)!.Shape.Hash);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task SeveralChangesInOneVersion_ShareIt_AndGatherTheirReasonsAsync() {
    // A8: the same reason given twice is one reason.
    var found = await _runAsync("""
        public record Cart : IEvent {
          [InVersions(From = 2, Reason = "Gifts")] public bool IsGift { get; init; }
          [InVersions(From = 2, Reason = "Gifts")] public string? Message { get; init; }
          [InVersions(Through = 1, Reason = "Card numbers are gone")] public string? Card { get; init; }
        }
        """, "new");
    var second = MessageContractLock.Parse(_content(found[1]), out _)!;

    await Assert.That(found.Length).IsEqualTo(2);
    await Assert.That(second.Reasons.ToArray()).IsEquivalentTo(["Card numbers are gone", "Gifts"]);
    await Assert.That(second.Shape.Fields.Select(static f => f.Name).ToArray()).IsEquivalentTo(["IsGift", "Message"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task WhyAFieldWasRemoved_DoesNotReplaceWhyItWasAddedAsync() {
    // The attribute has one reason, and by now it is about version 3. Version 2's is in its lock.
    const string removed = """
        public record Cart : IEvent {
          public required string CustomerName { get; init; }
          public decimal Total { get; init; }
          [InVersions(From = 2, Through = 2, Reason = "Coupons failed")] public string? Coupon { get; init; }
        }
        """;

    await Assert.That((await _runAsync(removed, "update", _locked(VERSION_1, 1), _locked(AS_IT_WAS_IN_2, 2))).Length).IsEqualTo(0);
    var third = await _runAsync(removed, "new", _locked(VERSION_1, 1), _locked(AS_IT_WAS_IN_2, 2));
    await Assert.That(third.Select(static d => MessageContractLock.Parse(_content(d), out _)!).Select(static l => $"v{l.Version} {l.Reasons[0]}").ToArray())
      .IsEquivalentTo(["v3 Coupons failed"]);

    // With no lock to keep it from, the one reason there is stands for both.
    var both = await _runAsync(removed, "new", _locked(VERSION_1, 1));
    await Assert.That(both.Select(static d => MessageContractLock.Parse(_content(d), out _)!).Select(static l => $"v{l.Version} {l.Reasons[0]}").ToArray())
      .IsEquivalentTo(["v2 Coupons failed", "v3 Coupons failed"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AVersionWithNoReasonAnywhere_IsMissingOneAsync() {
    // A10.
    var silent = VERSION_2.Replace(", Reason = \"Coupons\"", "");

    await Assert.That(_ids(await _runAsync(silent, _locked(VERSION_1, 1), _locked(AS_IT_WAS_IN_2, 2)))).IsEqualTo("WHIZ214 v2");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARenamedFieldRenamedAgain_HasTheNameOfEachVersionAsync() {
    var found = await _runAsync("""
        public record Cart : IEvent {
          [InVersions(Through = 1, Name = "A", Reason = "First")]
          [InVersions(From = 2, Through = 3, Name = "B", Reason = "Second")]
          public string? C { get; init; }
        }
        """, "new");

    await Assert.That(found.Select(static d => MessageContractLock.Parse(_content(d), out _)!.Shape.Fields[0].Name).ToArray()).IsEquivalentTo(["A", "B", "B", "C"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AClassThatBeginsLater_StartsAtItsOwnVersion_AndGrowsFromThereAsync() {
    // Example 7 and then 2: whole-type and field versions together.
    var found = await _runAsync("""
        [SchemaVersion("cart", 7, Reason = "Several buyers")]
        public record CartV7 : IEvent { public int Buyers { get; init; } [InVersions(From = 8, Reason = "Coupons")] public string? Coupon { get; init; } }
        """, "new");

    await Assert.That(found.Select(static d => MessageContractLock.Parse(_content(d), out _)!).Select(static l => $"v{l.Version} {l.Shape.Fields.Length} {l.Reasons[0]}").ToArray())
      .IsEquivalentTo(["v7 1 Several buyers", "v8 2 Coupons"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AVersionAnotherClassHas_IsClaimedTwiceAsync() {
    // D6.
    var source = VERSION_2 + "\n[SchemaVersion(typeof(Cart), 2, Reason = \"Buyers\")] public record CartV2 : IEvent;";

    await Assert.That(_ids(await _runAsync(source, _locked(VERSION_1, 1)))).IsEqualTo("WHIZ217 v2 WHIZ217 v2");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARenamedClassThatAlsoChanged_KeepsItsHistoryAsync() {
    // D2.
    const string pin = "aaaaaaaa-0000-0000-0000-000000000001";
    var renamed = $"[PinnedId(\"{pin}\")] " + VERSION_2.Replace("record Cart", "record Basket");

    await Assert.That(_ids(await _runAsync(renamed, _locked(VERSION_1, 1, pin)))).IsEqualTo("WHIZ211 v2");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task PositionalParameters_CanCarryTheAttributeAsync() {
    var found = await _runAsync("""
        public record Cart(Guid Id, [InVersions(From = 2, Reason = "Coupons")] string? Coupon = null, [property: InVersions(From = 3, Reason = "Notes")] string? Note = null) : IEvent;
        """, "new");

    await Assert.That(found.Select(static d => MessageContractLock.Parse(_content(d), out _)!.Shape.Fields.Length).ToArray()).IsEquivalentTo([1, 2, 3]);
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public required string Coupon { get; init; }", "From = 2")]
  [Arguments("public required int Coupon { get; init; }", "Through = 1")]
  [Arguments("public string Coupon { get; init; }", "From = 2")]
  [Arguments("[JsonRequired] public int Coupon { get; init; }", "From = 2")]
  public async Task AFieldMissingFromAVersion_MustBeReadableWithoutItAsync(string member, string versions) {
    var found = await _runAsync($$"""public record Cart : IEvent { [InVersions({{versions}}, Reason = "Coupons")] {{member}} }""", _locked(VERSION_1, 1));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ226");
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains("'Cart.Coupon'");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public int Coupon { get; init; }")]
  [Arguments("public bool Coupon { get; init; } = true;")]
  [Arguments("public string Coupon { get; init; } = \"none\";")]
  [Arguments("public List<int>? Coupon { get; init; }")]
  [Arguments("public required string? Coupon { get; init; }")] // Read as null when a document doesn't have it (#1874).
  public async Task AFieldWithADefaultOfAnyKind_IsFineAsync(string member) {
    await Assert.That(_ids(await _runAsync($$"""public record Cart : IEvent { [InVersions(From = 2, Reason = "Coupons")] {{member}} }""", _locked("public record Cart : IEvent;", 1))))
      .IsEqualTo("WHIZ211 v2");
  }

  /// <summary>
  /// A member every message had to have can be retired: later messages don't have it, so it can't stay required, and the class
  /// says so. That doesn't change what version 1 was, and its lock stays as it was released.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public string? CustomerName { get; init; }")]
  [Arguments("public string CustomerName { get; init; } = \"none\";")]
  [Arguments("public required string? CustomerName { get; init; }")]
  public async Task ARequiredMember_CanBeRetiredAsync(string member) {
    var source = $$"""public record Cart : IEvent { [InVersions(Through = 1, Reason = "Buyers")] {{member}} public decimal Total { get; init; } }""";
    var first = _locked(VERSION_1, 1);
    await Assert.That(_ids(await _runAsync(source, first))).IsEqualTo("WHIZ211 v2");

    var second = _locked("public record Cart : IEvent { public decimal Total { get; init; } }", 2);
    await Assert.That(_ids(await _runAsync(source, first, second))).IsEqualTo("");
    await Assert.That((await _runAsync(source, "update", first, second)).Select(static d => MessageContractLock.Parse(_content(d), out _)!.Version)).IsEquivalentTo([2])
      .Because("an update corrects version 2's reason, and has nothing to write for version 1");
  }

  /// <summary>Only what retiring it asks for: anything else is a change to a released version, and so is the same of a member that stays.</summary>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("""[InVersions(Through = 1, Reason = "Buyers")] public int? CustomerName { get; init; }""")]
  [Arguments("""[InVersions(Through = 1, Reason = "Buyers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CustomerName { get; init; }""")]
  [Arguments("""[InVersions(Through = 1, Name = "CustomerName", Reason = "Buyers")] public string? BuyerName { get; init; }""")]
  public async Task AnotherChangeToARetiredMember_OrTheSameToOneThatStays_IsFoundAsync(string member) {
    var source = $$"""public record Cart : IEvent { {{member}} public decimal Total { get; init; } }""";

    await Assert.That(_ids(await _runAsync(source, _locked(VERSION_1, 1)))).Contains("WHIZ210 v1");
  }

  /// <summary>A retired member that documents of its version could leave out keeps the value they replay with.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task TheDefaultOfARetiredMember_StillCannotChangeAsync() {
    const string WITH_DEFAULT = """public record Cart : IEvent { public string Currency { get; init; } = "USD"; }""";

    await Assert.That(_ids(await _runAsync(
      """public record Cart : IEvent { [InVersions(Through = 1, Reason = "Money")] public string Currency { get; init; } = "EUR"; }""", _locked(WITH_DEFAULT, 1)))).Contains("WHIZ210 v1");
    await Assert.That(_ids(await _runAsync(
      """public record Cart : IEvent { [InVersions(Through = 1, Reason = "Money")] public string? Currency { get; init; } = "EUR"; }""", _locked("public record Cart : IEvent { public string? Currency { get; init; } }", 1)))).Contains("WHIZ210 v1");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("[InVersions(From = 3, Through = 2)]", "before it starts")]
  [Arguments("[InVersions(From = -1)]", "from 1 up")]
  [Arguments("[InVersions(From = 20000)]", "more than 1000")]
  [Arguments("[InVersions(Through = 2, Name = \"A\")] [InVersions(From = 2, Through = 3, Name = \"B\")]", "version 2 is given twice")]
  [Arguments("[InVersions(From = 2)] [InVersions(Through = 3)]", "version 2 is given twice")]
  [Arguments("[InVersions(From = 2, Name = \"A\")]", "Through")]
  [Arguments("[InVersions(Through = 2, Name = \" \")]", "blank")]
  [Arguments("[InVersions]", "says nothing")]
  public async Task VersionsThatCannotBeRight_AreAnErrorThatSaysWhyAsync(string attributes, string because) {
    // A9.
    var found = await _runAsync($$"""public record Cart : IEvent { {{attributes}} public string? Coupon { get; init; } }""", _locked(VERSION_1, 1));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ227");
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains(because);
  }

  /// <summary>
  /// One name belongs to one field for as long as the message exists. A message at version 1 says nothing of its version, so
  /// where a name changed hands nothing tells whose an old value is, and it would land in the other field (#3375).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("2", "Code", "is called 'Code' in version 1, and 'Cart.Code' in version 2")]
  [Arguments("3", "Code", "is called 'Code' in version 1, and 'Cart.Code' in version 3")]
  [Arguments("3", "code", "is called 'code' in version 1, and 'Cart.Code' in version 3")]
  public async Task ANameThatChangesHands_IsAnErrorAsync(string from, string formerName, string because) {
    var clash = await _runAsync($$"""
        public record Cart : IEvent {
          [InVersions(Through = 2, Name = "{{formerName}}", Reason = "Split")] public string? Coupon { get; init; }
          [InVersions(From = {{from}}, Reason = "Split")] public string? Code { get; init; }
        }
        """, _locked(VERSION_1, 1));

    await Assert.That(_ids(clash)).IsEqualTo("WHIZ228");
    await Assert.That(clash[0].GetMessage(CultureInfo.InvariantCulture)).Contains(because);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AFormerNameTwoFieldsHad_IsAnErrorToo_AndAFieldMayHaveItsOwnNameBackAsync() {
    await Assert.That(_ids(await _runAsync("""
        public record Cart : IEvent {
          [InVersions(Through = 1, Name = "Code", Reason = "Split")] public string? Coupon { get; init; }
          [InVersions(From = 2, Through = 2, Name = "Code", Reason = "Split")] public string? Voucher { get; init; }
        }
        """, _locked(VERSION_1, 1)))).IsEqualTo("WHIZ228");
    await Assert.That((await _runAsync("""
        public record Cart : IEvent { [InVersions(From = 2, Through = 2, Name = "Voucher", Reason = "Tried another word")] public string? Coupon { get; init; } }
        """, "new")).Select(static d => d.Id).Distinct().ToArray()).IsEquivalentTo(["WHIZ223"]);
  }

  /// <summary>
  /// #3375: an older message is read into a member under its former name after the message is constructed. Where that can't
  /// be done, its value would be lost without a word.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public class Cart(string buyer) : IEvent { [InVersions(Through = 1, Name = \"Customer\", Reason = \"r\")] public string Buyer { get; } = buyer; }", true)]
  [Arguments("public record Cart : Base<int>, IEvent; public abstract record Base<T> { [InVersions(Through = 1, Name = \"Customer\", Reason = \"r\")] public string Buyer { get; init; } = \"\"; }", true)]
  [Arguments("public record struct Cart : IEvent { public Cart() { } [InVersions(Through = 1, Name = \"Customer\", Reason = \"r\")] public string Buyer { get; set; } = \"\"; }", true)]
  [Arguments("public record Cart : Base<int>, IEvent; public abstract record Base<T> { [InVersions(Through = 1, Name = \"Customer\", Reason = \"r\")] public string Buyer { get; set; } = \"\"; }", false)]
  [Arguments("public record Cart([property: InVersions(Through = 1, Name = \"Customer\", Reason = \"r\")] string Buyer) : IEvent;", false)]
  [Arguments("public class Cart(string? buyer) : IEvent { [InVersions(Through = 1, Reason = \"r\")] public string? Buyer { get; } = buyer; }", false)]
  public async Task AFormerNameNothingCanReadInto_IsAnErrorAsync(string type, bool isRefused) {
    var found = (await _runAsync(type)).Where(static d => d.Id == "WHIZ234").ToArray();

    await Assert.That(found.Length).IsEqualTo(isRefused ? 1 : 0);
    if (isRefused) {
      await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
      await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains("'Cart.Buyer'").And.Contains("'Customer'");
    }
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OnATypeThatIsNotAMessage_ItIsAnErrorAsync() {
    await Assert.That(_ids(await _runAsync(VERSION_1 + "\npublic record Line { [InVersions(From = 2)] public string? Note { get; init; } }", _locked(VERSION_1, 1))))
      .IsEqualTo("WHIZ229");
  }

  private const string CARRYING = "public record Cart : IEvent { public Address? Home { get; init; } } public record Address { public string? Street { get; init; } }";

  // Phil's rule: any change means a new version, a rename inside a carried type included.
  [Test]
  [RequiresAssemblyFiles]
  public async Task ARenameInsideACarriedType_NeedsANewVersionOfTheMessage_AndIsThenRightAsync() {
    const string renamed = "public record Address { [FormerName(\"Street\")] public string? Line { get; init; } }";
    const string cart = "public record Cart : IEvent { public Address? Home { get; init; } }\n" + renamed;
    const string versioned = "[SchemaVersion(2, Reason = \"Lines, not streets\")] " + cart;

    var unversioned = await _runAsync(cart, _locked(CARRYING, 1));
    await Assert.That(unversioned.Length).IsEqualTo(1);
    await Assert.That(unversioned[0].GetMessage(CultureInfo.InvariantCulture)).Contains("'Home.Street' is called 'Home.Line' now");
    await Assert.That(_ids(await _runAsync(versioned, _locked(CARRYING, 1), _locked(versioned, 2)))).IsEqualTo("");

    // Taking the mark off later would lose the value of every message of version 1.
    await Assert.That(await _runAsync(versioned.Replace("[FormerName(\"Street\")] ", ""), _locked(CARRYING, 1), _locked(versioned, 2))).IsNotEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public record Cart : IEvent { [FormerName(\"Sum\")] public int Total { get; init; } }", "InVersions")]
  [Arguments("public record Cart : IEvent; public record Line { [FormerName(\" \")] public int Units { get; init; } }", "blank")]
  [Arguments("public record Cart : IEvent; public record Line { [FormerName(\"Units\")] public int Units { get; init; } }", "its own name")]
  [Arguments("public record Cart : IEvent; public record Line { [FormerName(\"price\")] public int Units { get; init; } public int Price { get; init; } }", "'Price'")]
  [Arguments("public record Cart : IEvent; public record Line { [FormerName(\"Old\")] public int Units { get; init; } [FormerName(\"old\")] public int Price { get; init; } }", "'Price'")]
  public async Task AFormerNameThatCanNotBeRight_IsAnErrorAsync(string types, string why) {
    var found = (await _runAsync(types)).Where(static d => d.Id == "WHIZ235").ToArray();

    await Assert.That(found.Length).IsEqualTo(1);
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains(why);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ACarriedTypesFormerNameNothingCanReadInto_IsAnErrorAsync() {
    await Assert.That(_ids(await _runAsync("public record Cart : IEvent; public class Line(int units) { [FormerName(\"Count\")] public int Units { get; } = units; }")))
      .Contains("WHIZ234");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ABaseTypesMembers_AreTheMessagesOwnAsync() {
    var found = await _runAsync("""
        public abstract record Base { [InVersions(From = 2, Reason = "Tenants")] public string? Tenant { get; init; } }
        public record Cart : Base, IEvent { public int Total { get; init; } }
        """, "new");

    await Assert.That(found.Select(static d => MessageContractLock.Parse(_content(d), out _)!.Shape.Fields.Length).ToArray()).IsEquivalentTo([1, 2]);
  }

  [RequiresAssemblyFiles]
  private static Task<Diagnostic[]> _runAsync(string types, params (string Path, string? Text)[] files) => _runAsync(types, "", files);

  [RequiresAssemblyFiles]
  private static async Task<Diagnostic[]> _runAsync(string types, string mode, params (string Path, string? Text)[] files) => [..
    (await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(_source(types), files, new() { ["build_property.WhizbangLockContracts"] = mode }))
    .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal))
    .OrderBy(static d => d.GetMessage(CultureInfo.InvariantCulture), StringComparer.Ordinal)];

  [RequiresAssemblyFiles]
  private static (string Path, string? Text) _locked(string types, int version, string? pin = null) {
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(_source(types));
    var shape = MessageContractShapeReader.Read(compilation.GetTypeByMetadataName("TestApp.Cart")!, "event", compilation);
    return ($"/repo/.whizbang/contracts/TestApp.Cart/v{version}.json",
      new MessageContractLock("TestApp.Cart", version, "TestApp.Cart", pin, ["Because"], shape).ToJson());
  }

  // Each id with the version its message names, where it names one.
  private static string _ids(IEnumerable<Diagnostic> diagnostics) => string.Join(" ", diagnostics.Select(static d => {
    var before = d.GetMessage(CultureInfo.InvariantCulture).Split(" of message ");
    return before.Length > 1 ? $"{d.Id} v{before[0].Split(' ')[^1]}" : d.Id;
  }));

  private static string _content(Diagnostic diagnostic) => System.Text.Encoding.UTF8.GetString(
    System.Buffers.Text.Base64Url.DecodeFromChars(diagnostic.Properties[MessageContractAnalyzer.LOCK_PROPERTY]!.Split('.')[2]));

  private static string _source(string types) => $$"""
      #nullable enable
      using System;
      using System.Collections.Generic;
      using System.Text.Json.Serialization;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace TestApp;
      {{types}}
      """;
}
