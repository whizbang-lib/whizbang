// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests;

/// <summary>#3375: one hash stands for everything an assembly's locks say, so two builds can tell whether their messages are the same.</summary>
/// <docs>operations/startup/rolling-upgrades#the-same-message-contracts</docs>
/// <code-under-test>src/Whizbang.Generators/MessageContractFingerprintGenerator.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractFingerprintGeneratorTests {
  private static readonly (string, string?) _cart = _locked("Shop.Cart", 1, "Id");
  private static readonly (string, string?) _pay = _locked("Shop.Pay", 1, "Id");

  [Test]
  [RequiresAssemblyFiles]
  public async Task TheLocks_MakeOneHash_InAnyOrderAsync() {
    await Assert.That(_generated(_cart, _pay)).Contains("MessageContracts.Registered.RegisterLocks(typeof(MessageContractFingerprintInitializer).Assembly, ");
    await Assert.That(_generated(_pay, _cart)).IsEqualTo(_generated(_cart, _pay));
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnotherMessage_AnotherVersion_OrAnotherShape_MakesAnotherAsync() {
    string[] all = [
      _generated(_cart), _generated(_cart, _pay), _generated(_cart, _locked("Shop.Cart", 2, "Id")), _generated(_locked("Shop.Cart", 1, "Number")),
    ];

    await Assert.That(all.Distinct().Count()).IsEqualTo(all.Length);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task WithoutALock_OrWithOneThatCanNotBeRead_NothingIsSaidAsync() {
    await Assert.That(_generated()).IsEqualTo("");
    await Assert.That(_generated(("/repo/.whizbang/contracts/Shop.Cart/v1.json", "{"))).IsEqualTo("");
    await Assert.That(_generated(_pay, ("/repo/.whizbang/contracts/Shop.Cart/v1.json", "{"))).IsEqualTo("")
      .Because("left out, the hash would say that what the others say is all there is");
    await Assert.That(_generated(("/repo/.whizbang/represented/Shop.Cart/v1.json", _cart.Item2))).IsEqualTo("").Because("another service's message is no contract of this one");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockWithoutText_IsOneThatCanNotBeRead_SoNothingIsSaidAsync() {
    (string, string?) unread = ("/repo/.whizbang/contracts/Shop.Cart/v1.json", null);

    await Assert.That(_generated(unread)).IsEqualTo("");
    await Assert.That(_generated(_pay, unread)).IsEqualTo("").Because("left out, the hash would say that what the others say is all there is");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OnlyTheProjectsOwnLocks_AreHashed_WhenItsFolderIsKnownAsync() {
    // Every library the project references brings its locks too, and they are no contracts of this assembly.
    (string, string?) own = ("/repo/Shop/.whizbang/contracts/Shop.Cart/v1.json", _cart.Item2);
    (string, string?) anothers = ("/repo/Sales/.whizbang/contracts/Shop.Pay/v1.json", _pay.Item2);

    var ownOnly = _generatedIn("/repo/Shop/", own);

    await Assert.That(ownOnly).Contains("MessageContracts.Registered.RegisterLocks(");
    await Assert.That(_generatedIn("/repo/Shop/", own, anothers)).IsEqualTo(ownOnly);
    await Assert.That(_generated(own, anothers)).IsNotEqualTo(ownOnly).Because("with no folder known, every lock is taken for the project's own");
    await Assert.That(_generatedIn("/repo/Shop/", anothers)).IsEqualTo("");
  }

  [RequiresAssemblyFiles]
  private static string _generated(params (string, string?)[] files) =>
    string.Join("\n", GeneratorTestHelper.RunGenerator<MessageContractFingerprintGenerator>("public class Nothing;", files).GeneratedTrees.Select(static t => t.ToString()));

  [RequiresAssemblyFiles]
  private static string _generatedIn(string projectFolder, params (string Path, string? Text)[] files) =>
    string.Join("\n", CSharpGeneratorDriver.Create(
        generators: [new MessageContractFingerprintGenerator().AsSourceGenerator()],
        additionalTexts: [.. files.Select(static f => (AdditionalText)new LockFile(f.Path, f.Text))],
        parseOptions: null,
        optionsProvider: new BuildProperties(new() { ["build_property.ProjectDir"] = projectFolder }))
      .RunGenerators(GeneratorTestHelper.CreateCompilation("public class Nothing;"))
      .GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

  private sealed class LockFile(string path, string? text) : AdditionalText {
    public override string Path { get; } = path;

    public override SourceText? GetText(CancellationToken cancellationToken = default) => text is null ? null : SourceText.From(text);
  }

  private sealed class BuildProperties(Dictionary<string, string> properties) : AnalyzerConfigOptionsProvider {
    public override AnalyzerConfigOptions GlobalOptions { get; } = new Properties(properties);

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Properties([]);

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Properties([]);
  }

  private sealed class Properties(Dictionary<string, string> properties) : AnalyzerConfigOptions {
    public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => properties.TryGetValue(key, out value);
  }

  private static (string, string?) _locked(string message, int version, string field) => ($"/repo/.whizbang/contracts/{message}/v{version}.json",
    new MessageContractLock(message, version, message, null, [], new("event", [new ContractField(field, "guid")], [])).ToJson());
}
