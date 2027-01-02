// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Integration.Tests.ContractLocks;

/// <summary>
/// A library's locks go where it goes (#3375): into its package, and along a project reference. What a service reads as a type
/// of its own is then checked against the library's locks with no copy to keep, a removed event's included.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/build/SoftwareExtravaganza.Whizbang.Generators.ContractLocks.targets</code-under-test>
[Category("Integration")]
[Category("MessageContracts")]
[ParallelLimiter<ContractLockBuildTests.TwoBuilds>]
public class ContractLocksOfALibraryTests {
  private const string CART = "public record Cart([property: StreamId] Guid Id, decimal Total) : IEvent;\n";
  private const string PAY = "public record Pay([property: StreamId] Guid Id) : ICommand;\n";
  private const string SHIP = "public record Ship([property: StreamId] Guid Id) : ICommand;\n";
  private const string READS = "[RepresentsMessage(\"Shop.Cart, Sales\")] public record Mine([property: StreamId] Guid Id, decimal Total) : IEvent;";
  private const string CAN_NOT = "[RepresentsMessage(\"Shop.Cart, Sales\")] public record Mine([property: StreamId] Guid Id, int Total) : IEvent;";

  // A library whose event was removed: only its lock is left of it.
  private static async Task<ContractLockProject> _salesAsync() {
    var sales = await ContractLockProject.CreateAsync(CART + PAY);
    await sales.ExtendAsync("<AssemblyName>Sales</AssemblyName><PackageId>Sales</PackageId><Version>1.0.0</Version>");
    await sales.RunCliAsync("lock --new");
    await sales.WriteAsync(PAY);
    await sales.RunCliAsync("remove Cart --reason Gone");
    return sales;
  }

  [Test]
  public async Task OfAProjectReference_AreAtHand_AndAreNotTheProjectsOwnAsync() {
    using var sales = await _salesAsync();
    using var shipping = await ContractLockProject.CreateAsync(SHIP + READS);
    await shipping.ExtendAsync("", $"<ProjectReference Include=\"{sales.Folder}/App.csproj\" />");

    await _checksAsync(shipping, sales.ReadLocks()["Shop.Cart/v1.json"]);
  }

  [Test]
  public async Task OfAPackage_AreAtHand_AndAreNotTheProjectsOwnAsync() {
    using var sales = await _salesAsync();
    var packages = await sales.PackAsync();
    using var shipping = await ContractLockProject.CreateAsync(SHIP + READS);
    await shipping.ExtendAsync(
      $"<RestoreAdditionalProjectSources>{packages}</RestoreAdditionalProjectSources><RestorePackagesPath>{shipping.Folder}/obj/packages</RestorePackagesPath>", "<PackageReference Include=\"Sales\" Version=\"1.0.0\" />");

    await _checksAsync(shipping, sales.ReadLocks()["Shop.Cart/v1.json"]);
  }

  private static async Task _checksAsync(ContractLockProject shipping, string lockOfCart) {
    var locking = await shipping.BuildAsync("new");
    await Assert.That(locking.Built).IsTrue().Because(locking.Output);
    await Assert.That(shipping.ReadLocks().Keys.ToArray()).IsEquivalentTo(["Shop.Ship/v1.json"]).Because("the library's messages are the library's to lock");
    var own = await shipping.BuildAsync();
    await Assert.That(own.Built).IsTrue().Because(own.Output);

    // A copy of the same lock, kept from before the library brought it, is no second one.
    var copy = Path.Combine(shipping.Folder, ".whizbang", "represented", "Shop.Cart", "v1.json");
    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
    await File.WriteAllTextAsync(copy, lockOfCart);
    var copied = await shipping.BuildAsync();
    await Assert.That(copied.Built).IsTrue().Because(copied.Output);

    await shipping.WriteAsync(SHIP + CAN_NOT);
    var refused = await shipping.BuildAsync();
    await Assert.That(refused.Built).IsFalse();
    await Assert.That(refused.Output).Contains("WHIZ233").And.Contains("'Total' is int here, and the message has decimal");

    // Turned off, the library's locks are left where they are. A copy is there because someone wants it used.
    File.Move(copy, copy + ".unused");
    await Assert.That((await shipping.BuildAsync(arguments: "-p:WhizbangContractLocks=false")).Output).DoesNotContain("WHIZ233");
  }
}
