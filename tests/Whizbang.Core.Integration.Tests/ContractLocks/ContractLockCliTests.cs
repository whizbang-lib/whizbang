// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Integration.Tests.ContractLocks;

/// <summary>
/// <c>whizbang contracts</c> as the process a developer runs, on real projects: the same bytes as the build option writes
/// (scenario row B7 of message contract locking), and no guess without a terminal (B5).
/// </summary>
/// <docs>tools/cli-contracts</docs>
[Category("Integration")]
[Category("MessageContracts")]
[ParallelLimiter<ContractLockBuildTests.TwoBuilds>]
public class ContractLockCliTests {
  private const string MESSAGES = """
      public record Cart([property: StreamId] Guid Id, decimal Total, Status Status, List<Line>? Lines = null, string Note = "naïve, 日本 & <b>") : IEvent;
      public record Line(string Name, int Count = 1);
      public enum Status { Open, Paid }
      public record Pay([property: StreamId] Guid Id) : ICommand;
      """;

  [Test]
  public async Task TheCommandAndTheBuildOption_WriteTheSameFilesAsync() {
    using var byCommand = await ContractLockProject.CreateAsync(MESSAGES);
    using var byBuild = await ContractLockProject.CreateAsync(MESSAGES);

    var command = await byCommand.RunCliAsync("lock --new");
    var build = await byBuild.BuildAsync("new");

    await Assert.That(command.Exit).IsEqualTo(0).Because(command.Output);
    await Assert.That(command.Output).Contains("locked Shop.Cart v1");
    await Assert.That(build.Built).IsTrue().Because(build.Output);
    await Assert.That(byCommand.ReadLocks().Keys.ToArray()).IsEquivalentTo(["Shop.Cart/v1.json", "Shop.Pay/v1.json"]);
    await Assert.That(byCommand.ReadLocks()).IsEquivalentTo(byBuild.ReadLocks());

    await byCommand.WriteAsync(MESSAGES.Replace("decimal Total", "double Total", StringComparison.Ordinal));
    await byBuild.WriteAsync(MESSAGES.Replace("decimal Total", "double Total", StringComparison.Ordinal));
    var updated = await byCommand.RunCliAsync("lock --update");
    await byBuild.BuildAsync("update");
    await Assert.That(updated.Exit).IsEqualTo(0).Because(updated.Output);
    await Assert.That(byCommand.ReadLocks()["Shop.Cart/v1.json"]).Contains("\"double\"");
    await Assert.That(byCommand.ReadLocks()).IsEquivalentTo(byBuild.ReadLocks());
  }

  [Test]
  public async Task Verify_RefusesAReleasedVersionRewrittenWithItsCodeAsync() {
    // C8: everything agrees in the project, so only the shared branch shows what happened.
    using var project = await ContractLockProject.CreateAsync(MESSAGES);
    await project.InitializeGitAsync();
    await project.RunCliAsync("lock --new");
    await project.CommitAsync(push: true);
    await Assert.That((await project.RunCliAsync("verify")).Exit).IsEqualTo(0);

    await project.WriteAsync(MESSAGES.Replace("decimal Total", "double Total", StringComparison.Ordinal));
    Directory.Delete(project.Locks, recursive: true);
    await project.RunCliAsync("lock --new");
    await Assert.That((await project.BuildAsync()).Built).IsTrue();

    var verified = await project.RunCliAsync("verify");
    await Assert.That(verified.Exit).IsEqualTo(1);
    await Assert.That(verified.Output).Contains("version 1 of 'Shop.Cart' is released and was changed: 'Total' was decimal and is double");
  }

  /// <summary>
  /// An event's whole end, and back: its class deleted, the build refusing, the removal recorded, and the class written back
  /// from its lock, which the build then finds to be exactly what was locked.
  /// </summary>
  [Test]
  public async Task AnEventRemovedAndRestored_BuildsAtEachStepAsync() {
    var others = string.Join("\n", MESSAGES.Split('\n').Where(static line => line.Contains(" Pay(", StringComparison.Ordinal)));
    using var project = await ContractLockProject.CreateAsync(MESSAGES);
    await project.RunCliAsync("lock --new");
    var locks = project.ReadLocks();

    await project.WriteAsync(others);
    var refused = await project.BuildAsync();
    await Assert.That(refused.Built).IsFalse();
    await Assert.That(refused.Output).Contains("WHIZ221").And.Contains("whizbang contracts remove Shop.Cart");

    var removed = await project.RunCliAsync("remove Cart --reason \"Carts are gone\"");
    await Assert.That(removed.Exit).IsEqualTo(0).Because(removed.Output);
    var without = await project.BuildAsync();
    await Assert.That(without.Built).IsTrue().Because(without.Output);

    var restored = await project.RunCliAsync("restore Cart");
    await Assert.That(restored.Exit).IsEqualTo(0).Because(restored.Output);
    var back = await project.BuildAsync();
    await Assert.That(back.Built).IsTrue().Because(back.Output);
    await Assert.That(project.ReadLocks()).IsEquivalentTo(locks).Because("neither touches what was locked");
  }

  [Test]
  public async Task WithoutATerminal_ItNamesBothFlags_AndWhenRefusedItSaysWhyAsync() {
    using var project = await ContractLockProject.CreateAsync(MESSAGES);

    var unsaid = await project.RunCliAsync("lock");
    await Assert.That(unsaid.Exit).IsEqualTo(2);
    await Assert.That(unsaid.Output).Contains("--new").And.Contains("--update");
    await Assert.That(project.ReadLocks().Count).IsEqualTo(0);

    await project.RunCliAsync("lock --new");
    await project.WriteAsync(MESSAGES.Replace("decimal Total", "double Total", StringComparison.Ordinal));
    var refused = await project.RunCliAsync("lock --new");
    await Assert.That(refused.Exit).IsEqualTo(1);
    await Assert.That(refused.Output).Contains("'Total' was decimal and is double");

    var status = await project.RunCliAsync("status");
    await Assert.That(status.Exit).IsEqualTo(0);
    await Assert.That(status.Output).Contains("Shop.Cart  event    v1").And.Contains("WHIZ210");
  }
}
