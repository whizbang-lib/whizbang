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
/// The build check of message contract locking, from source and lock files to diagnostics: rows A1 to A3, A9 to A11, C4,
/// C5, D1, D3 to D5, D8 to D10 and G1. The locks are the ones the shape reader itself produces, so a check that read a
/// message differently from a lock would show here.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Analyzers/MessageContractAnalyzer.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Contracts/DeclaredContractReader.cs</code-under-test>
[Category("Analyzers")]
[Category("MessageContracts")]
public class MessageContractAnalyzerTests {
  private const string PIN_A = "aaaaaaaa-0000-0000-0000-000000000001";
  private const string PIN_B = "bbbbbbbb-0000-0000-0000-000000000002";
  private const string CART = "public record Cart : IEvent { public decimal Total { get; init; } }";
  private const string CART_CHANGED = "public record Cart : IEvent { public decimal Total { get; init; } public string? Coupon { get; init; } }";

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProjectThatNeverLocked_GetsOneErrorWithBothCommandsAsync() {
    var found = await _runAsync(CART + "\npublic record Pay : ICommand;");

    await Assert.That(_ids(found)).IsEqualTo("WHIZ212");
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(_text(found[0])).Contains("2 message(s)");
    await Assert.That(_text(found[0])).Contains("whizbang contracts lock --new");
    await Assert.That(_text(found[0])).Contains("dotnet build -p:WhizbangLockContracts=new");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockedMessage_BuildsAsync() {
    await Assert.That(_ids(await _runAsync(CART, _locked(CART, "Cart")))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AChangedMessage_IsAnErrorOnItsType_NamingTheFieldAndBothWaysToLockAsync() {
    var found = await _runAsync(CART_CHANGED, _locked(CART, "Cart"));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ210");
    await Assert.That(_text(found[0])).Contains("'Cart' changed since version 1 of message 'TestApp.Cart' was locked: added 'Coupon' (string)");
    await Assert.That(_text(found[0])).Contains("whizbang contracts lock --new");
    await Assert.That(_text(found[0])).Contains("dotnet build -p:WhizbangLockContracts=update");
    await Assert.That(found[0].Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(_lineOf(CART_CHANGED, "Cart"));
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnAttributedChange_StillNeedsItsLockAsync() {
    var changed = """[SchemaVersion(2, Reason = "Coupons")] """ + CART_CHANGED;

    await Assert.That(_ids(await _runAsync(changed, _locked(CART, "Cart")))).IsEqualTo("WHIZ211");
    await Assert.That(_ids(await _runAsync(changed, _locked(CART, "Cart"), _locked(changed, "Cart", version: 2)))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AVersionThatSkips_AndAVersionWithNoReason_AreErrorsAsync() {
    var skipped = """[SchemaVersion(3, Reason = "Coupons")] """ + CART_CHANGED;
    var silent = "[SchemaVersion(2)] " + CART_CHANGED;

    await Assert.That(_ids(await _runAsync(skipped, _locked(CART, "Cart")))).IsEqualTo("WHIZ213");
    await Assert.That(_ids(await _runAsync(silent, _locked(CART, "Cart"), _locked(silent, "Cart", version: 2)))).IsEqualTo("WHIZ214");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TheTwoSettings_TurnOffWhatTheyNameAsync() {
    var silent = "[SchemaVersion(2)] " + CART_CHANGED;

    await Assert.That(_ids(await _runAsync(silent, [_locked(CART, "Cart"), _locked(silent, "Cart", version: 2)], "WhizbangRequireContractReason"))).IsEqualTo("");
    await Assert.That(_ids(await _runAsync(CART_CHANGED, [_locked(CART, "Cart")], "WhizbangRequireContractReason"))).IsEqualTo("WHIZ210");
    await Assert.That(_ids(await _runAsync(CART_CHANGED, [_locked(CART, "Cart")], "WhizbangContractLocks"))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("", "it is empty")]
  [Arguments("<<<<<<< HEAD\n{}", "it still has a Git conflict")]
  [Arguments("{", "it isn't a whole lock file")]
  [Arguments("""{ "format": 99 }""", "a newer version of Whizbang wrote it")]
  public async Task ALockFileThatCannotBeUsed_IsTheOnlyErrorAsync(string text, string because) {
    // C5: with one lock unreadable, what the others say about the project can't be trusted.
    const string path = "/repo/.whizbang/contracts/TestApp.Cart/v1.json";
    var found = await _runAsync(CART_CHANGED, (path, text));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ215");
    await Assert.That(_text(found[0])).Contains(path);
    await Assert.That(_text(found[0])).Contains(because);
    await Assert.That(found[0].Location.GetLineSpan().Path).IsEqualTo(path);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockFileWithoutText_IsAnEmptyOneAsync() {
    const string path = "/repo/.whizbang/contracts/TestApp.Cart/v1.json";
    var found = await _runAsync(CART_CHANGED, (path, null));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ215");
    await Assert.That(_text(found[0])).Contains(path).And.Contains("it is empty. Restore it from Git.");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockEditedByHand_IsTheOnlyError_AndSaysSoAsync() {
    // The hash is of the shape that was locked, so a shape written in by hand doesn't have it.
    var (path, locked) = _locked(CART, "Cart");
    await Assert.That(locked!).Contains("\"decimal\"");
    var found = await _runAsync(CART_CHANGED, (path, locked!.Replace("\"decimal\"", "\"string\"")));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ215");
    await Assert.That(_text(found[0])).Contains(path)
      .And.Contains("its content isn't what was locked. Restore it from Git: locks are written by the lock command, never by hand.");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockUnderAnotherVersionsName_IsTheOnlyError_AndSaysSoAsync() {
    const string path = "/repo/.whizbang/contracts/TestApp.Cart/v2.json";
    var found = await _runAsync(CART_CHANGED, _locked(CART, "Cart"), (path, _locked(CART, "Cart").Item2));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ215");
    await Assert.That(_text(found[0])).Contains(path).And.Contains("its name gives another version than its content. Restore it from Git.");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OneVersionOfOneMessageInTwoFiles_IsAnErrorOnTheSecondAsync() {
    // By path, so which of the two is reported doesn't depend on the order the build lists them in.
    const string first = "/repo/.whizbang/contracts/Basket/v1.json";
    var second = _locked(CART, "Cart");
    var found = await _runAsync(CART_CHANGED, second, (first, second.Item2));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ215");
    await Assert.That(_text(found[0])).Contains(second.Item1)
      .And.Contains("another file already holds the same version of the same message. Keep the one that was merged first.");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TypesThatPointAtEachOther_AndAtThemselves_AreErrorsAsync() {
    var found = await _runAsync("""
        [SchemaVersion(typeof(B), 2, Reason = "Coupons")] public record A : IEvent;
        [SchemaVersion(typeof(A), 3, Reason = "Coupons")] public record B : IEvent;
        [SchemaVersion(typeof(C), 2, Reason = "Coupons")] public record C : IEvent;
        """, _locked(CART, "Cart"));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ216 WHIZ216 WHIZ216");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ATypePointedAt_ThroughAnotherType_IsTheMessageAsync() {
    var source = CART + """

        [SchemaVersion(typeof(Cart), 2, Reason = "Coupons")] public record CartV2 : IEvent;
        [SchemaVersion(typeof(CartV2), 3, Reason = "Coupons")] public record CartV3 : IEvent;
        [SchemaVersion("TestApp.Cart", 4, Reason = "Coupons")] public record CartV4 : IEvent;
        """;

    await Assert.That(_ids(await _runAsync(source,
      _locked(CART, "Cart"), _locked(source, "CartV2", version: 2, message: "TestApp.Cart"),
      _locked(source, "CartV3", version: 3, message: "TestApp.Cart"), _locked(source, "CartV4", version: 4, message: "TestApp.Cart")))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OneVersionTwice_AndOnePinnedIdTwice_AreErrorsAsync() {
    await Assert.That(_ids(await _runAsync(CART + "\n[SchemaVersion(\"TestApp.Cart\", 1)] public record Other : IEvent;", _locked(CART, "Cart"))))
      .IsEqualTo("WHIZ217 WHIZ217");
    await Assert.That(_ids(await _runAsync($"[PinnedId(\"{PIN_A}\")] {CART}\n[PinnedId(\"{PIN_A}\")] public record Other : IEvent;", _locked(CART, "Cart"))))
      .IsEqualTo("WHIZ218 WHIZ218");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AKeyOrAPinnedIdThatChanged_IsAnErrorAsync() {
    await Assert.That(_ids(await _runAsync("[SchemaVersion(\"basket\", 1)] " + CART, _locked(CART, "Cart")))).IsEqualTo("WHIZ219");
    await Assert.That(_ids(await _runAsync($"[PinnedId(\"{PIN_B}\")] {CART}", _locked($"[PinnedId(\"{PIN_A}\")] {CART}", "Cart", pin: PIN_A)))).IsEqualTo("WHIZ220");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARenamedMessage_BuildsWithItsOldLockAsync() {
    // D1: by its pinned id, and by the ledger when the lock was written before it had one.
    var renamed = $"[PinnedId(\"{PIN_A}\")] " + CART.Replace("Cart", "Basket");
    var ledger = ("/repo/.whizbang/pinned-type-ledger.json",
      $$"""{ "version": 1, "types": [ { "pinnedId": "{{PIN_A}}", "clrTypeName": "TestApp.Basket", "formerNames": ["TestApp.Cart"] } ] }""");

    await Assert.That(_ids(await _runAsync(renamed, _locked(CART, "Cart", pin: PIN_A)))).IsEqualTo("");
    await Assert.That(_ids(await _runAsync(renamed, _locked(CART, "Cart"), ledger))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ADeletedEvent_IsAnErrorAsync() {
    var found = await _runAsync("public record Other : ICommand;", _locked(CART, "Cart"), _locked("public record Other : ICommand;", "Other", kind: "command"));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ221");
    await Assert.That(_text(found[0])).Contains("TestApp.Cart");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ADeletedEventRecordedAsRemoved_Builds_AndItsClassIsRefusedWhileTheRecordIsThereAsync() {
    var removal = ("/repo/.whizbang/contracts/TestApp.Cart/removed.json", new MessageContractRemoval("TestApp.Cart", 1, "Nobody sends it").ToJson());

    await Assert.That(_ids(await _runAsync("public record Other : ICommand;", _locked(CART, "Cart"), _locked("public record Other : ICommand;", "Other", kind: "command"), removal))).IsEqualTo("");
    var back = await _runAsync(CART, _locked(CART, "Cart"), removal);
    await Assert.That(_ids(back)).IsEqualTo("WHIZ236");
    await Assert.That(_text(back[0])).Contains("TestApp.Cart").And.Contains("Nobody sends it").And.Contains("whizbang contracts restore");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockBuild_CarriesEachFile_InsteadOfTheErrorItPutsRightAsync() {
    var found = await _lockBuildAsync("new", CART + "\npublic record Pay : ICommand;");

    await Assert.That(_ids(found)).IsEqualTo("WHIZ223 WHIZ223");
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Info);
    var (kind, file, content) = _carried(found[0]);
    await Assert.That(kind).IsEqualTo("Add");
    await Assert.That(file).IsEqualTo("TestApp.Cart/v1.json");
    await Assert.That(content).IsEqualTo(_locked(CART, "Cart").Item2);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockBuild_ThatFindsNothingToDo_CarriesNothingAsync() {
    await Assert.That(_ids(await _lockBuildAsync("new", CART, _locked(CART, "Cart")))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnUpdate_CarriesTheRewriteOfWhatChangedAsync() {
    var found = await _lockBuildAsync("UPDATE", CART_CHANGED, _locked(CART, "Cart"));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ223");
    await Assert.That(_carried(found[0]).Kind).IsEqualTo("Rewrite");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockBuild_StillReportsWhatItCannotPutRight_AndCarriesNothingAsync() {
    // B4 and G4: refused as a whole.
    await Assert.That(_ids(await _lockBuildAsync("new", CART_CHANGED + "\npublic record Pay : ICommand;", _locked(CART, "Cart")))).IsEqualTo("WHIZ210");
    await Assert.That(_ids(await _lockBuildAsync("new", CART + """

        [SchemaVersion("TestApp.Cart", 1)] public record Other : IEvent;
        """))).IsEqualTo("WHIZ217 WHIZ217");
    await Assert.That(_ids(await _lockBuildAsync("new", CART, ("/repo/.whizbang/contracts/TestApp.Cart/v1.json", "")))).IsEqualTo("WHIZ215");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("true")]
  [Arguments("1")]
  [Arguments("both")]
  public async Task ALockBuildWithoutAMode_AsksForOneAsync(string mode) {
    // B5.
    var found = await _lockBuildAsync(mode, CART);

    await Assert.That(_ids(found)).IsEqualTo("WHIZ222");
    await Assert.That(_text(found[0])).Contains("'new'");
    await Assert.That(_text(found[0])).Contains("'update'");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnEmptyMode_IsAnOrdinaryBuildAsync() {
    // G5: MSBuild hands over every visible property, set or not.
    await Assert.That(_ids(await _lockBuildAsync("", CART))).IsEqualTo("WHIZ212");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageAnotherGeneratorWrote_IsCheckedAndLockedTooAsync() {
    // A saga's events are generated, sent and stored like any others.
    var generated = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
      "// <auto-generated/>\n" + _source("public record SagaStarted : IEvent;"), path: "Saga.g.cs");
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(_source(CART)).AddSyntaxTrees(generated);

    var found = await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(
      compilation, null, new() { ["build_property.WhizbangLockContracts"] = "new" });

    await Assert.That(found.Where(static d => d.Id == "WHIZ223").Select(static d => _carried(d).File).ToArray())
      .IsEquivalentTo(["TestApp.Cart/v1.json", "TestApp.SagaStarted/v1.json"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OnlyMessagesThatCanBeSent_AreCheckedAsync() {
    await Assert.That(_ids(await _runAsync("""
        public abstract record Base : IEvent;
        public interface IPaid : IEvent { }
        public record Page<T> : IEvent;
        public record NotAMessage;
        """))).IsEqualTo("");
  }

  [RequiresAssemblyFiles]
  private static async Task<Diagnostic[]> _runAsync(string types, params (string, string?)[] files) => await _runAsync(types, files, null);

  [RequiresAssemblyFiles]
  private static async Task<Diagnostic[]> _runAsync(string types, (string, string?)[] files, string? off) => [..
    (await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(_source(types), files,
      off is null ? null : new() { ["build_property." + off] = "false" }))
    .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal))
    .OrderBy(static d => d.Location.SourceSpan.Start)];

  [RequiresAssemblyFiles]
  private static async Task<Diagnostic[]> _lockBuildAsync(string mode, string types, params (string, string?)[] files) => [..
    (await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(
      _source(types), files, new() { ["build_property.WhizbangLockContracts"] = mode }))
    .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal))
    .OrderBy(static d => d.Location.SourceSpan.Start).ThenBy(static d => _text(d), StringComparer.Ordinal)];

  private static (string Kind, string File, string Content) _carried(Diagnostic diagnostic) {
    var parts = diagnostic.Properties[MessageContractAnalyzer.LOCK_PROPERTY]!.Split('.');
    return (parts[0], _decoded(parts[1]), _decoded(parts[2]));
  }

  private static string _decoded(string part) =>
    System.Text.Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(part));

  [RequiresAssemblyFiles]
  private static (string, string?) _locked(
      string types, string type, int version = 1, string? message = null, string? pin = null, string kind = "event") {
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(_source(types));
    var shape = MessageContractShapeReader.Read(compilation.GetTypeByMetadataName("TestApp." + type)!, kind, compilation);
    message ??= "TestApp." + type;
    return ($"/repo/.whizbang/contracts/{message}/v{version}.json",
      new MessageContractLock(message, version, "TestApp." + type, pin, [], shape).ToJson());
  }

  private static string _ids(IEnumerable<Diagnostic> diagnostics) => string.Join(" ", diagnostics.Select(static d => d.Id));

  private static string _text(Diagnostic diagnostic) => diagnostic.GetMessage(CultureInfo.InvariantCulture);

  private static int _lineOf(string types, string text) {
    var source = _source(types);
    return source[..source.IndexOf(" " + text + " ", StringComparison.Ordinal)].Count(static c => c == '\n');
  }

  private static string _source(string types) => $$"""
      #nullable enable
      using System;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace TestApp;
      {{types}}
      """;
}
