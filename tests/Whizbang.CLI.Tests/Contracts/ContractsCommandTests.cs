// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.CLI.Contracts;

namespace Whizbang.CLI.Tests.Contracts;

/// <summary>
/// #3372: <c>whizbang contracts</c>. <c>lock</c> runs the project's build in the mode asked for, asks when none is given, and
/// never guesses without a terminal; <c>status</c> shows what is locked and what the build check finds.
/// </summary>
/// <docs>tools/cli-contracts</docs>
/// <code-under-test>tools/Whizbang.CLI/Contracts/ContractsCommand.cs</code-under-test>
public class ContractsCommandTests {
  private const string CHANGED = "/app/Cart.cs(4,15): error WHIZ210: 'Cart' changed since version 2 of message 'Shop.Cart' was locked: added 'Coupon' (string). [/app/App.csproj]";
  private const string LOCKED = "  Whizbang: locked Shop.Cart v1";

  [Test]
  [Arguments("--new", "new")]
  [Arguments("--update", "update")]
  public async Task ALockWithAMode_RunsThatBuild_AndShowsWhatItLockedAsync(string flag, string mode) {
    var run = await _runAsync(["lock", flag, "--project", "src/App", "--shared-branch", "release"], [new(true, ["  App -> /app/App.dll", LOCKED, "Build succeeded."])]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(run.Builds).IsEquivalentTo([$"src/App -p:WhizbangLockContracts={mode} -p:WhizbangSharedBranch=release"]);
    await Assert.That(run.Output.Trim()).IsEqualTo("locked Shop.Cart v1");
  }

  [Test]
  public async Task WithoutAProject_TheFolderIsBuiltAsync() {
    await Assert.That((await _runAsync(["lock", "--new"], [new(true, [LOCKED])])).Builds).IsEquivalentTo(["/work -p:WhizbangLockContracts=new"]);
  }

  [Test]
  public async Task ARefusedLock_ShowsEachReasonOnceAsync() {
    // MSBuild prints an error where it happens and again at the end.
    var run = await _runAsync(["lock", "--new"], [new(false, [CHANGED, "Build FAILED.", "", CHANGED, "    1 Error(s)"])]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error.Trim()).IsEqualTo(
      "/app/Cart.cs(4,15): WHIZ210: 'Cart' changed since version 2 of message 'Shop.Cart' was locked: added 'Coupon' (string).");
  }

  [Test]
  public async Task ABuildThatFailsForAnotherReason_ShowsItsErrorsAsync() {
    // G4.
    var run = await _runAsync(["lock", "--new"], [new(false, ["/app/A.cs(1,1): error CS0029: Cannot convert [/app/App.csproj]"])]);
    var silent = await _runAsync(["lock", "--new"], [new(false, ["MSBUILD : no project here"])]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error).Contains("CS0029: Cannot convert");
    await Assert.That(silent.Error).Contains("no project here");
  }

  [Test]
  public async Task NeitherFlag_WithoutATerminal_FailsAndNamesBothAsync() {
    // B5.
    var run = await _runAsync(["lock"], []);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
    await Assert.That(run.Error).Contains("--new");
    await Assert.That(run.Error).Contains("--update");
    await Assert.That(run.Builds.Count).IsEqualTo(0);
  }

  [Test]
  public async Task BothFlags_IsNoAnswerEitherAsync() {
    await Assert.That((await _runAsync(["lock", "--new", "--update"], [])).Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
  }

  [Test]
  public async Task NeitherFlag_WithNothingChangedUnderALock_IsNewWithoutAskingAsync() {
    // Nothing could be updated, so there is nothing to choose.
    var run = await _runAsync(["lock"], [new(false, ["CSC : error WHIZ212: never locked [/app/App.csproj]"]), new(true, [LOCKED])], answers: []);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(run.Builds).IsEquivalentTo(["/work", "/work -p:WhizbangLockContracts=new"]);
    await Assert.That(run.Asked.Count).IsEqualTo(0);
  }

  [Test]
  [Arguments("u", "/work -p:WhizbangLockContracts=update")]
  [Arguments("Update", "/work -p:WhizbangLockContracts=update")]
  [Arguments("n", "/work -p:WhizbangLockContracts=new")]
  public async Task NeitherFlag_WithAMessageChangedUnderItsLock_AsksAsync(string answer, string build) {
    var run = await _runAsync(["lock"], [new(false, [CHANGED]), new(true, [LOCKED])], answers: ["what?", answer]);

    await Assert.That(run.Builds[1]).IsEqualTo(build);
    await Assert.That(run.Output).Contains("'Cart' changed since version 2");
    await Assert.That(run.Asked.Count).IsEqualTo(2).Because("an answer that is neither is asked again");
  }

  [Test]
  public async Task AnEmptyAnswer_WritesNothingAsync() {
    var run = await _runAsync(["lock"], [new(false, [CHANGED])], answers: [""]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Builds.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Status_ListsTheLatestVersions_AndWhatTheCheckFindsAsync() {
    var folder = Directory.CreateTempSubdirectory("whizbang-contracts-status-").FullName;
    try {
      _write(folder, "Shop.Cart/v1.json", """{ "message": "Shop.Cart", "version": 1, "kind": "event" }""");
      _write(folder, "Shop.Cart/v2.json", """{ "message": "Shop.Cart", "version": 2, "kind": "event" }""");
      _write(folder, "Shop.Cart/v10.json", """{ "message": "Shop.Cart", "version": 10, "kind": "event" }""");
      _write(folder, "Shop.Pay/v1.json", """{ "message": "Shop.Pay", "version": 1, "kind": "command" }""");
      _write(folder, "Shop.Bad/v1.json", "<<<<<<< HEAD");

      var run = await _runAsync(["status", "--project", Path.Combine(folder, "App.csproj")], [new(false, [CHANGED, CHANGED])], folder: folder);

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

      await Assert.That((await _runAsync(["status"], [new(true, ["Build succeeded."])], folder: folder)).Output).Contains("Every message matches its lock.");
    } finally {
      Directory.Delete(folder, recursive: true);
    }
  }

  [Test]
  public async Task Verify_PassesOnlyWhenTheBuildAndTheReleasedLocksDoAsync() {
    string[] lost = ["Shop.Cart/v1.json: version 1 of 'Shop.Cart' is released and is gone. Restore the file."];

    var passes = await _runAsync(["verify"], [new(true, [])]);
    await Assert.That(passes.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(passes.Output).Contains("match their locks");
    var unbuilt = await _runAsync(["verify"], [new(false, [CHANGED, CHANGED])]);
    await Assert.That(unbuilt.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(unbuilt.Error.Split("WHIZ210").Length).IsEqualTo(2);
    // C8: code and lock were changed together, so the build has nothing to say.
    var changed = await _runAsync(["verify"], [new(true, [])], released: lost);
    await Assert.That(changed.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(changed.Error.Trim()).IsEqualTo(lost[0]);
    var both = await _runAsync(["verify"], [new(false, [CHANGED])], released: lost);
    await Assert.That(both.Error).Contains("WHIZ210").And.Contains("is released and is gone").Because("one run says everything there is to fix");
  }

  [Test]
  public async Task Verify_ChecksTheRepositoryTheProjectIsInAsync() {
    var folder = Directory.CreateTempSubdirectory("whizbang-contracts-verify-").FullName;
    try {
      await File.WriteAllTextAsync(Path.Combine(folder, "App.csproj"), "<Project />");

      await Assert.That((await _runAsync(["verify", "--project", "App.csproj", "--shared-branch", "release", "--since", "abc"], [new(true, [])], folder: folder)).Checked)
        .IsEqualTo($"{folder} release abc");
      await Assert.That((await _runAsync(["verify", "-p", folder], [new(true, [])])).Checked).IsEqualTo($"{folder}  ");
    } finally {
      Directory.Delete(folder, recursive: true);
    }
  }

  [Test]
  public async Task Verify_AfterABuildOfItsOwn_OnlyComparesWithTheSharedBranchAsync() {
    // A pipeline that has just built the solution has run the build check already.
    var run = await _runAsync(["verify", "--no-build"], [], released: ["Shop.Cart/v1.json: gone"]);

    await Assert.That(run.Builds.Count).IsEqualTo(0);
    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That((await _runAsync(["verify", "--no-build"], [])).Output).Contains("every released lock is as it was");
    await Assert.That((await _runAsync(["status", "--no-build"], [])).Error).Contains("--no-build");
  }

  [Test]
  public async Task Since_IsOnlyForVerifyAsync() {
    await Assert.That((await _runAsync(["lock", "--new", "--since", "abc"], [])).Error).Contains("--since");
    await Assert.That((await _runAsync(["verify", "--new"], [])).Error).Contains("--new");
  }

  [Test]
  public async Task HelpAndWrongArguments_ExplainThemselvesAsync() {
    await Assert.That((await _runAsync(["--help"], [])).Output).Contains("whizbang contracts lock");
    await Assert.That((await _runAsync([], [])).Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
    await Assert.That((await _runAsync(["open"], [])).Error).Contains("open");
    await Assert.That((await _runAsync(["lock", "--news"], [])).Error).Contains("--news");
    await Assert.That((await _runAsync(["lock", "--new", "--project"], [])).Error).Contains("--project needs a value");
  }

  private static void _write(string folder, string file, string text) {
    var path = Path.Combine(folder, ".whizbang", "contracts", file);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
  }

  private static async Task<(int Exit, string Output, string Error, List<string> Builds, List<string> Asked, string Checked)> _runAsync(
      string[] args, BuildResult[] results, string[]? answers = null, string folder = "/work", string[]? released = null) {
    await using var output = new StringWriter();
    await using var error = new StringWriter();
    var builds = new List<string>();
    var asked = new List<string>();
    var checkedWith = "";
    Func<string, Task<string?>>? ask = answers is null ? null : question => {
      asked.Add(question);
      return Task.FromResult<string?>(answers[asked.Count - 1]);
    };
    var exit = await ContractsCommand.RunAsync(args, output, error, new ContractsEnvironment((arguments, _) => {
      builds.Add(string.Join(" ", arguments));
      return Task.FromResult(results[builds.Count - 1]);
    }, ask, folder, (around, branch, since, _) => {
      checkedWith = $"{around} {branch} {since}";
      return Task.FromResult<IReadOnlyList<string>>(released ?? []);
    }), CancellationToken.None);
    return (exit, output.ToString(), error.ToString(), builds, asked, checkedWith);
  }
}
