// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.CLI.Contracts;
using Whizbang.CLI.Tests.Contracts;
using Whizbang.Generators.Contracts;

namespace Whizbang.CLI.Component.Tests.Contracts;

/// <summary><c>whizbang contracts restore</c> writes an event's class back from its lock, and never over a file.</summary>
/// <docs>tools/cli-contracts</docs>
/// <code-under-test>tools/Whizbang.CLI/Contracts/ContractsCommand.cs</code-under-test>
public class ContractRestoreCommandTests {
  private string _folder = "";

  [Before(Test)]
  public void MakeProject() {
    _folder = Directory.CreateTempSubdirectory("whizbang-contracts-restore-").FullName;
    File.WriteAllText(Path.Combine(_folder, "App.csproj"), "<Project />");
    var locks = Directory.CreateDirectory(Path.Combine(_folder, ".whizbang", "contracts", "Shop.Cart")).FullName;
    foreach (var (version, field) in new[] { (1, "Total"), (2, "Sum") }) {
      File.WriteAllText(Path.Combine(locks, $"v{version}.json"),
        new MessageContractLock("Shop.Cart", version, "Shop.Cart", null, [], new("event", [new(field, "decimal")], [])).ToJson());
    }
    File.WriteAllText(_removal, new MessageContractRemoval("Shop.Cart", 2, "Nobody sends it").ToJson());
  }

  [After(Test)]
  public void DeleteProject() => Directory.Delete(_folder, recursive: true);

  private string _removal => Path.Combine(_folder, ".whizbang", "contracts", "Shop.Cart", "removed.json");

  [Test]
  public async Task TheLatestVersion_ComesBack_AndIsNoLongerRemovedAsync() {
    var run = await _runAsync("restore", "Cart");

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(run.Output).Contains("Cart.cs").And.Contains("v2");
    await Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder, "Cart.cs"))).Contains("record Cart :").And.Contains("decimal Sum");
    await Assert.That(File.Exists(_removal)).IsFalse();
  }

  [Test]
  public async Task AnEarlierVersion_ComesBackBesideIt_AndTheEventStaysRemovedAsync() {
    var run = await _runAsync("restore", "Shop.Cart", "--version", "1", "--output", "Old/CartBefore.cs");

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder, "Old", "CartBefore.cs"))).Contains("record CartV1 :").And.Contains("decimal Total");
    await Assert.That(File.Exists(_removal)).IsTrue();
  }

  /// <summary>
  /// A library that deleted an event still brings its locks. A service that has such events stored writes the class into its own
  /// project, and the library's files stay as they came.
  /// </summary>
  [Test]
  [Arguments("whizbang/contracts", "")]
  [Arguments(".whizbang/contracts", "")]
  [Arguments("whizbang/contracts", "whizbang/contracts")]
  public async Task ALibrarysEvent_ComesBackInThisProjectAsync(string where, string given) {
    var library = Directory.CreateDirectory(Path.Combine(_folder, "packages", "sales")).FullName;
    var gift = Directory.CreateDirectory(Path.Combine(library, where, "Sales.Gift")).FullName;
    await File.WriteAllTextAsync(Path.Combine(gift, "v1.json"),
      new MessageContractLock("Sales.Gift", 1, "Sales.Gift", null, [], new("event", [new("Code", "string")], [])).ToJson());
    await File.WriteAllTextAsync(Path.Combine(gift, "removed.json"), new MessageContractRemoval("Sales.Gift", 1, "No more gifts").ToJson());

    var run = await _runAsync("restore", "Gift", "--from", Path.Combine(library, given));

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE).Because(run.Error);
    await Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder, "Gift.cs"))).Contains("record Gift :").And.Contains("string Code");
    await Assert.That(File.Exists(Path.Combine(gift, "removed.json"))).IsTrue();
  }

  [Test]
  public async Task WithALibrary_OnlyItsEventsAreLookedAtAsync() {
    var run = await _runAsync("restore", "Cart", "--from", Path.Combine(_folder, "nowhere"));

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error).Contains("no message 'Cart'");
    await Assert.That(File.Exists(Path.Combine(_folder, "Cart.cs"))).IsFalse();
  }

  [Test]
  public async Task AFileThatIsThere_IsNeverWrittenOver_AndTheRecordStaysAsync() {
    await File.WriteAllTextAsync(Path.Combine(_folder, "Cart.cs"), "// mine");

    var run = await _runAsync("restore", "Cart");

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error).Contains("Cart.cs").And.Contains("--output");
    await Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder, "Cart.cs"))).IsEqualTo("// mine");
    await Assert.That(File.Exists(_removal)).IsTrue();
  }

  [Test]
  public async Task AVersionThatWasNeverLocked_IsRefused_NamingTheOnesThatWereAsync() {
    var run = await _runAsync("restore", "Cart", "--version", "7");

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error).Contains("1, 2");
  }

  [Test]
  [Arguments("restore")]
  [Arguments("restore", "Cart", "--version", "two")]
  [Arguments("restore", "Cart", "--reason", "x")]
  [Arguments("remove", "Cart", "--reason", "x", "--version", "1")]
  public async Task ArgumentsThatCanNotBeUsed_AreRefusedAsync(params string[] args) {
    await Assert.That((await _runAsync(args)).Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
  }

  private Task<(int Exit, string Output, string Error, List<string> Builds, List<string> Asked, string Checked)> _runAsync(params string[] args) =>
    ContractsCommandRunner.RunAsync(args, [], folder: _folder);
}
