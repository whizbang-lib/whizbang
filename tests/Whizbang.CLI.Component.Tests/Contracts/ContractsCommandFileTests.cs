// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.CLI.Contracts;
using Whizbang.CLI.Tests.Contracts;

namespace Whizbang.CLI.Component.Tests.Contracts;

/// <summary>The parts of <c>whizbang contracts</c> that read the project's own files: what is locked, and which repository it is in.</summary>
/// <docs>tools/cli-contracts</docs>
/// <code-under-test>tools/Whizbang.CLI/Contracts/ContractInventory.cs</code-under-test>
/// <code-under-test>tools/Whizbang.CLI/Contracts/ContractsCommand.cs</code-under-test>
public class ContractsCommandFileTests {
  [Test]
  public async Task Status_ListsTheLatestVersions_AndWhatTheCheckFindsAsync() {
    var folder = Directory.CreateTempSubdirectory("whizbang-contracts-status-").FullName;
    try {
      _write(folder, "Shop.Cart/v1.json", """{ "message": "Shop.Cart", "version": 1, "kind": "event" }""");
      _write(folder, "Shop.Cart/v2.json", """{ "message": "Shop.Cart", "version": 2, "kind": "event" }""");
      _write(folder, "Shop.Cart/v10.json", """{ "message": "Shop.Cart", "version": 10, "kind": "event" }""");
      _write(folder, "Shop.Pay/v1.json", """{ "message": "Shop.Pay", "version": 1, "kind": "command" }""");
      _write(folder, "Shop.Bad/v1.json", "<<<<<<< HEAD");

      var run = await ContractsCommandRunner.RunAsync(["status", "--project", Path.Combine(folder, "App.csproj")], [new(false, [ContractsCommandRunner.CHANGED, ContractsCommandRunner.CHANGED])], folder: folder);

      await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE).Because("a status is an answer, not a check");
      await Assert.That(run.Output).Contains("Shop.Cart  event    v10");
      await Assert.That(run.Output).Contains("Shop.Pay   command  v1");
      await Assert.That(run.Output).Contains("Shop.Bad/v1.json can't be read");
      await Assert.That(run.Output.Split("WHIZ210").Length).IsEqualTo(2);
    } finally {
      Directory.Delete(folder, recursive: true);
    }
  }

  [Test]
  public async Task Status_OfAProjectThatIsInOrder_SaysSoAsync() {
    var folder = Directory.CreateTempSubdirectory("whizbang-contracts-status-").FullName;
    try {
      _write(folder, "Shop.Pay/v1.json", """{ "message": "Shop.Pay", "version": 1, "kind": "command" }""");

      await Assert.That((await ContractsCommandRunner.RunAsync(["status"], [new(true, ["Build succeeded."])], folder: folder)).Output).Contains("Every message matches its lock.");
    } finally {
      Directory.Delete(folder, recursive: true);
    }
  }

  [Test]
  public async Task Verify_ChecksTheRepositoryTheProjectIsInAsync() {
    var folder = Directory.CreateTempSubdirectory("whizbang-contracts-verify-").FullName;
    try {
      await File.WriteAllTextAsync(Path.Combine(folder, "App.csproj"), "<Project />");

      await Assert.That((await ContractsCommandRunner.RunAsync(["verify", "--project", "App.csproj", "--shared-branch", "release", "--since", "abc"], [new(true, [])], folder: folder)).Checked)
        .IsEqualTo($"{folder} release abc");
      await Assert.That((await ContractsCommandRunner.RunAsync(["verify", "-p", folder], [new(true, [])])).Checked).IsEqualTo($"{folder}  ");
    } finally {
      Directory.Delete(folder, recursive: true);
    }
  }

  private static void _write(string folder, string file, string text) {
    var path = Path.Combine(folder, ".whizbang", "contracts", file);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
  }
}
