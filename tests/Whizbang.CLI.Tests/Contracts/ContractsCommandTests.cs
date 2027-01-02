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
  private const string LOCKED = "  Whizbang: locked Shop.Cart v1";

  [Test]
  [Arguments("--new", "new")]
  [Arguments("--update", "update")]
  public async Task ALockWithAMode_RunsThatBuild_AndShowsWhatItLockedAsync(string flag, string mode) {
    var run = await ContractsCommandRunner.RunAsync(["lock", flag, "--project", "src/App", "--shared-branch", "release"], [new(true, ["  App -> /app/App.dll", LOCKED, "Build succeeded."])]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(run.Builds).IsEquivalentTo([$"src/App -p:WhizbangLockContracts={mode} -p:WhizbangSharedBranch=release"]);
    await Assert.That(run.Output.Trim()).IsEqualTo("locked Shop.Cart v1");
  }

  [Test]
  public async Task WithoutAProject_TheFolderIsBuiltAsync() {
    await Assert.That((await ContractsCommandRunner.RunAsync(["lock", "--new"], [new(true, [LOCKED])])).Builds).IsEquivalentTo(["/work -p:WhizbangLockContracts=new"]);
  }

  [Test]
  public async Task ARefusedLock_ShowsEachReasonOnceAsync() {
    // MSBuild prints an error where it happens and again at the end.
    var run = await ContractsCommandRunner.RunAsync(["lock", "--new"], [new(false, [ContractsCommandRunner.CHANGED, "Build FAILED.", "", ContractsCommandRunner.CHANGED, "    1 Error(s)"])]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error.Trim()).IsEqualTo(
      "/app/Cart.cs(4,15): WHIZ210: 'Cart' changed since version 2 of message 'Shop.Cart' was locked: added 'Coupon' (string).");
  }

  [Test]
  public async Task ABuildThatFailsForAnotherReason_ShowsItsErrorsAsync() {
    // G4.
    var run = await ContractsCommandRunner.RunAsync(["lock", "--new"], [new(false, ["/app/A.cs(1,1): error CS0029: Cannot convert [/app/App.csproj]"])]);
    var silent = await ContractsCommandRunner.RunAsync(["lock", "--new"], [new(false, ["MSBUILD : no project here"])]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Error).Contains("CS0029: Cannot convert");
    await Assert.That(silent.Error).Contains("no project here");
  }

  [Test]
  public async Task NeitherFlag_WithoutATerminal_FailsAndNamesBothAsync() {
    // B5.
    var run = await ContractsCommandRunner.RunAsync(["lock"], []);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
    await Assert.That(run.Error).Contains("--new");
    await Assert.That(run.Error).Contains("--update");
    await Assert.That(run.Builds.Count).IsEqualTo(0);
  }

  [Test]
  public async Task BothFlags_IsNoAnswerEitherAsync() {
    await Assert.That((await ContractsCommandRunner.RunAsync(["lock", "--new", "--update"], [])).Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
  }

  [Test]
  public async Task NeitherFlag_WithNothingChangedUnderALock_IsNewWithoutAskingAsync() {
    // Nothing could be updated, so there is nothing to choose.
    var run = await ContractsCommandRunner.RunAsync(["lock"], [new(false, ["CSC : error WHIZ212: never locked [/app/App.csproj]"]), new(true, [LOCKED])], answers: []);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(run.Builds).IsEquivalentTo(["/work", "/work -p:WhizbangLockContracts=new"]);
    await Assert.That(run.Asked.Count).IsEqualTo(0);
  }

  [Test]
  [Arguments("u", "/work -p:WhizbangLockContracts=update")]
  [Arguments("Update", "/work -p:WhizbangLockContracts=update")]
  [Arguments("n", "/work -p:WhizbangLockContracts=new")]
  public async Task NeitherFlag_WithAMessageChangedUnderItsLock_AsksAsync(string answer, string build) {
    var run = await ContractsCommandRunner.RunAsync(["lock"], [new(false, [ContractsCommandRunner.CHANGED]), new(true, [LOCKED])], answers: ["what?", answer]);

    await Assert.That(run.Builds[1]).IsEqualTo(build);
    await Assert.That(run.Output).Contains("'Cart' changed since version 2");
    await Assert.That(run.Asked.Count).IsEqualTo(2).Because("an answer that is neither is asked again");
  }

  [Test]
  public async Task AnEmptyAnswer_WritesNothingAsync() {
    var run = await ContractsCommandRunner.RunAsync(["lock"], [new(false, [ContractsCommandRunner.CHANGED])], answers: [""]);

    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(run.Builds.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Verify_PassesOnlyWhenTheBuildAndTheReleasedLocksDoAsync() {
    string[] lost = ["Shop.Cart/v1.json: version 1 of 'Shop.Cart' is released and is gone. Restore the file."];

    var passes = await ContractsCommandRunner.RunAsync(["verify"], [new(true, [])]);
    await Assert.That(passes.Exit).IsEqualTo(ContractsCommand.EXIT_DONE);
    await Assert.That(passes.Output).Contains("match their locks");
    var unbuilt = await ContractsCommandRunner.RunAsync(["verify"], [new(false, [ContractsCommandRunner.CHANGED, ContractsCommandRunner.CHANGED])]);
    await Assert.That(unbuilt.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(unbuilt.Error.Split("WHIZ210").Length).IsEqualTo(2);
    // C8: code and lock were changed together, so the build has nothing to say.
    var changed = await ContractsCommandRunner.RunAsync(["verify"], [new(true, [])], released: lost);
    await Assert.That(changed.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That(changed.Error.Trim()).IsEqualTo(lost[0]);
    var both = await ContractsCommandRunner.RunAsync(["verify"], [new(false, [ContractsCommandRunner.CHANGED])], released: lost);
    await Assert.That(both.Error).Contains("WHIZ210").And.Contains("is released and is gone").Because("one run says everything there is to fix");
  }

  [Test]
  public async Task Verify_AfterABuildOfItsOwn_OnlyComparesWithTheSharedBranchAsync() {
    // A pipeline that has just built the solution has run the build check already.
    var run = await ContractsCommandRunner.RunAsync(["verify", "--no-build"], [], released: ["Shop.Cart/v1.json: gone"]);

    await Assert.That(run.Builds.Count).IsEqualTo(0);
    await Assert.That(run.Exit).IsEqualTo(ContractsCommand.EXIT_REFUSED);
    await Assert.That((await ContractsCommandRunner.RunAsync(["verify", "--no-build"], [])).Output).Contains("Every released lock is as it was");
    await Assert.That((await ContractsCommandRunner.RunAsync(["status", "--no-build"], [])).Error).Contains("--no-build");
  }

  [Test]
  public async Task Since_IsOnlyForVerifyAsync() {
    await Assert.That((await ContractsCommandRunner.RunAsync(["lock", "--new", "--since", "abc"], [])).Error).Contains("--since");
    await Assert.That((await ContractsCommandRunner.RunAsync(["verify", "--new"], [])).Error).Contains("--new");
  }

  [Test]
  public async Task HelpAndWrongArguments_ExplainThemselvesAsync() {
    await Assert.That((await ContractsCommandRunner.RunAsync(["--help"], [])).Output).Contains("whizbang contracts lock");
    await Assert.That((await ContractsCommandRunner.RunAsync([], [])).Exit).IsEqualTo(ContractsCommand.EXIT_USAGE);
    await Assert.That((await ContractsCommandRunner.RunAsync(["open"], [])).Error).Contains("open");
    await Assert.That((await ContractsCommandRunner.RunAsync(["lock", "--news"], [])).Error).Contains("--news");
    await Assert.That((await ContractsCommandRunner.RunAsync(["lock", "--new", "--project"], [])).Error).Contains("--project needs a value");
  }
}
