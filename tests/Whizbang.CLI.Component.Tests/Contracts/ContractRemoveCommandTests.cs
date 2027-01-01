// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.CLI.Contracts;
using Whizbang.CLI.Tests.Contracts;
using Whizbang.Generators.Contracts;

namespace Whizbang.CLI.Component.Tests.Contracts;

/// <summary><c>whizbang contracts remove</c> records that an event's class is deleted on purpose, and touches nothing else.</summary>
/// <docs>tools/cli-contracts</docs>
/// <code-under-test>tools/Whizbang.CLI/Contracts/ContractsCommand.cs</code-under-test>
/// <code-under-test>tools/Whizbang.CLI/Contracts/LockedMessages.cs</code-under-test>
public class ContractRemoveCommandTests {
  private string _folder = "";

  [Before(Test)]
  public void MakeProject() {
    _folder = Directory.CreateTempSubdirectory("whizbang-contracts-remove-").FullName;
    File.WriteAllText(Path.Combine(_folder, "App.csproj"), "<Project />");
    _lock("Shop.Cart", 1);
    _lock("Shop.Cart", 2);
    _lock("Shop.Pay", 1, kind: "command");
    _lock("Old.Order", 1);
    _lock("New.Order", 1);
    _lock("billing.invoice", 1, type: "Billing.InvoiceSent");
  }

  [After(Test)]
  public void DeleteProject() => Directory.Delete(_folder, recursive: true);

  [Test]
  [Arguments("Shop.Cart")]
  [Arguments("Cart")]
  public async Task AnEvent_IsRecordedAsRemoved_WithItsLocksAsTheyWereAsync(string name) {
    var before = _files();

    var run = await _runAsync("remove", name, "--reason", "Nobody sends it");

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(run.Output).Contains("Shop.Cart").And.Contains("v2").And.Contains("Delete its class");
    await Assert.That(run.Builds).IsEmpty().Because("the class may be gone already, and then nothing builds until this is written");
    await Assert.That(MessageContractRemoval.Parse(_read("Shop.Cart/removed.json"), out _)).IsEqualTo(new MessageContractRemoval("Shop.Cart", 2, "Nobody sends it"));
    await Assert.That(_files().Where(static f => !f.Key.EndsWith("removed.json", StringComparison.Ordinal))).IsEquivalentTo(before);
  }

  [Test]
  public async Task AMessageWithAKeyOfItsOwn_IsFoundByItsTypeAsync() {
    await Assert.That((await _runAsync("remove", "InvoiceSent", "--reason", "Moved")).Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(_read("billing.invoice/removed.json")).Contains("\"message\": \"billing.invoice\"");
  }

  [Test]
  [Arguments("Shop.Nothing", "no message 'Shop.Nothing' is locked")]
  [Arguments("Order", "New.Order")]
  [Arguments("Shop.Pay", "command")]
  public async Task WhatCanNotBeRemoved_IsRefused_AndNothingIsWrittenAsync(string name, string why) {
    var run = await _runAsync("remove", name, "--reason", "Because");

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error).Contains(why);
    await Assert.That(_files().Keys.Where(static f => f.EndsWith("removed.json", StringComparison.Ordinal))).IsEmpty();
  }

  [Test]
  public async Task AnEventRemovedBefore_SaysSoAsync() {
    await _runAsync("remove", "Shop.Cart", "--reason", "First");

    var again = await _runAsync("remove", "Shop.Cart", "--reason", "Second");

    await Assert.That(again.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(again.Error).Contains("First");
    await Assert.That(_read("Shop.Cart/removed.json")).Contains("First");
  }

  [Test]
  [Arguments("remove")]
  [Arguments("remove", "Shop.Cart")]
  [Arguments("remove", "Shop.Cart", "--reason", " ")]
  [Arguments("remove", "Shop.Cart", "Shop.Pay", "--reason", "Two at once")]
  [Arguments("lock", "Shop.Cart", "--new")]
  public async Task ArgumentsThatCanNotBeUsed_AreRefusedAsync(params string[] args) {
    await Assert.That((await _runAsync(args)).Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
  }

  [Test]
  public async Task Status_SaysWhatWasRemovedAsync() {
    await _runAsync("remove", "Shop.Cart", "--reason", "Nobody sends it");

    var status = await ContractsCommandRunner.RunAsync(["status"], [new(true, [])], folder: _folder);

    await Assert.That(status.Output).Contains("Shop.Cart        event    v2  removed: Nobody sends it");
  }

  private Task<(int Exit, string Output, string Error, List<string> Builds, List<string> Asked, string Checked)> _runAsync(params string[] args) =>
    ContractsCommandRunner.RunAsync(args, [], folder: _folder);

  private void _lock(string message, int version, string kind = "event", string? type = null) {
    var folder = Directory.CreateDirectory(Path.Combine(_folder, ".whizbang", "contracts", message)).FullName;
    File.WriteAllText(Path.Combine(folder, $"v{version}.json"),
      new MessageContractLock(message, version, type ?? message, null, [], new(kind, [new("Total", "decimal")], [])).ToJson());
  }

  private string _read(string file) => File.ReadAllText(Path.Combine(_folder, ".whizbang", "contracts", file));

  private Dictionary<string, string> _files() => Directory.EnumerateFiles(_folder, "*.json", SearchOption.AllDirectories)
    .ToDictionary(static f => f, File.ReadAllText, StringComparer.Ordinal);
}
