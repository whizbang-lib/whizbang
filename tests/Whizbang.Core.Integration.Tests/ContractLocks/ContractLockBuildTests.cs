// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Integration.Tests.ContractLocks;

/// <summary>
/// <c>dotnet build -p:WhizbangLockContracts=new|update</c> on real projects in real Git repositories: scenario rows A3, B1
/// to B6, B8, B9, G1, G4 and G5 of message contract locking.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
[Category("Integration")]
[Category("MessageContracts")]
[ParallelLimiter<TwoBuilds>]
public class ContractLockBuildTests {
  /// <summary>Each test runs several builds, which use every core they find.</summary>
  public sealed class TwoBuilds : TUnit.Core.Interfaces.IParallelLimit {
    /// <inheritdoc />
    public int Limit => 2;
  }

  private const string CART = "public record Cart([property: StreamId] Guid Id, decimal Total) : IEvent;";
  private const string CART_CHANGED = "public record Cart([property: StreamId] Guid Id, decimal Total, string? Coupon = null) : IEvent;";
  private const string CART_VERSION_2 = """[SchemaVersion(2, Reason = "Coupons")] """ + CART_CHANGED;
  private const string PAY = "\npublic record Pay([property: StreamId] Guid Id) : ICommand;";

  // Both can use the assembly under test, and compile on every operating system.
  private static readonly string _twoFrameworks = $"net{Environment.Version.Major}.0;net{Environment.Version.Major}.0-windows";

  [Test]
  public async Task TheFirstLock_RecordsEveryMessage_AndOrdinaryBuildsNeverWriteAsync() {
    // G1, A3, B6 and G5.
    using var project = await ContractLockProject.CreateAsync(CART + PAY);

    var before = await project.BuildAsync();
    await Assert.That(before.Built).IsFalse();
    await Assert.That(before.Output).Contains("WHIZ212");
    await Assert.That(project.ReadLocks().Count).IsEqualTo(0);

    var locking = await project.BuildAsync("new");
    await Assert.That(locking.Built).IsTrue().Because(locking.Output);
    await Assert.That(locking.Output).Contains("Shop.Cart v1");
    var locks = project.ReadLocks();
    await Assert.That(locks.Keys.ToArray()).IsEquivalentTo(["Shop.Cart/v1.json", "Shop.Pay/v1.json"]);
    await Assert.That(locks["Shop.Cart/v1.json"]).Contains("\"name\": \"Total\", \"type\": \"decimal\"");

    var written = File.GetLastWriteTimeUtc(Path.Combine(project.Locks, "Shop.Cart", "v1.json"));
    var after = await project.BuildAsync();
    await Assert.That(after.Built).IsTrue().Because(after.Output);
    var again = await project.BuildAsync("new");
    await Assert.That(again.Built).IsTrue().Because(again.Output);
    await Assert.That(again.Output).Contains("nothing to lock");
    await Assert.That(project.ReadLocks()).IsEquivalentTo(locks);
    await Assert.That(File.GetLastWriteTimeUtc(Path.Combine(project.Locks, "Shop.Cart", "v1.json"))).IsEqualTo(written);
  }

  [Test]
  public async Task AChange_FailsTheBuild_UntilItsNewVersionIsLockedAsync() {
    // B2: the old file is untouched.
    using var project = await ContractLockProject.CreateAsync(CART);
    await project.BuildAsync("new");
    var locks = project.ReadLocks();

    await project.WriteAsync(CART_CHANGED);
    var changed = await project.BuildAsync();
    await Assert.That(changed.Built).IsFalse();
    await Assert.That(changed.Output).Contains("WHIZ210");
    var refused = await project.BuildAsync("new");
    await Assert.That(refused.Built).IsFalse();
    await Assert.That(refused.Output).Contains("WHIZ210");
    await Assert.That(project.ReadLocks()).IsEquivalentTo(locks);

    await project.WriteAsync(CART_VERSION_2);
    var locking = await project.BuildAsync("new");
    await Assert.That(locking.Built).IsTrue().Because(locking.Output);
    var after = project.ReadLocks();
    await Assert.That(after.Keys.ToArray()).IsEquivalentTo(["Shop.Cart/v1.json", "Shop.Cart/v2.json"]);
    await Assert.That(after["Shop.Cart/v1.json"]).IsEqualTo(locks["Shop.Cart/v1.json"]);
    await Assert.That((await project.BuildAsync()).Built).IsTrue();
  }

  [Test]
  public async Task AnUpdate_RewritesAVersion_UntilItIsReleasedAsync() {
    // B1, B3 and B4.
    using var project = await ContractLockProject.CreateAsync(CART);
    await project.InitializeGitAsync();
    await project.BuildAsync("new");
    await project.CommitAsync(push: true);

    await project.WriteAsync(CART_VERSION_2 + PAY);
    await project.BuildAsync("new");
    await project.CommitAsync(push: false);

    // Version 2 was committed but never shared, so it can still change.
    await project.WriteAsync(CART_VERSION_2.Replace("string? Coupon", "int? Coupon", StringComparison.Ordinal) + PAY);
    var updated = await project.BuildAsync("update");
    await Assert.That(updated.Built).IsTrue().Because(updated.Output);
    await Assert.That(project.ReadLocks()["Shop.Cart/v2.json"]).Contains("\"name\": \"Coupon\", \"type\": \"int\"");
    await project.CommitAsync(push: true);

    // Shared now. The change to Pay would be refused with it even if Pay were not.
    var locks = project.ReadLocks();
    await project.WriteAsync(CART_VERSION_2 + PAY.Replace("Guid Id", "Guid Id, int Count", StringComparison.Ordinal));
    var refused = await project.BuildAsync("update");
    await Assert.That(refused.Built).IsFalse();
    await Assert.That(refused.Output).Contains("WHIZ224");
    await Assert.That(refused.Output).Contains("WhizbangLockContracts=new");
    await Assert.That(project.ReadLocks()).IsEquivalentTo(locks);
  }

  [Test]
  public async Task AnUpdate_WithASharedRepositoryItCannotSee_IsRefusedAsync() {
    // Nothing says whether the version was released, so nothing is rewritten. Without any shared repository there is
    // nobody it could have been released to.
    using var project = await ContractLockProject.CreateAsync(CART);
    await project.BuildAsync("new");
    await project.WriteAsync(CART_CHANGED);
    await project.InitializeGitAsync();
    var locks = project.ReadLocks();

    var refused = await project.BuildAsync("update");
    await Assert.That(refused.Built).IsFalse();
    await Assert.That(refused.Output).Contains("WHIZ225");
    await Assert.That(refused.Output).Contains("WhizbangSharedBranch");
    await Assert.That(project.ReadLocks()).IsEquivalentTo(locks);

    await project.GitAsync("remote remove origin");
    var updated = await project.BuildAsync("update");
    await Assert.That(updated.Built).IsTrue().Because(updated.Output);
    await Assert.That(project.ReadLocks()["Shop.Cart/v1.json"]).Contains("Coupon");
  }

  [Test]
  public async Task WhenTheBuildHasOtherErrors_NothingIsWrittenAsync() {
    // G4.
    using var project = await ContractLockProject.CreateAsync(CART + "\npublic class Broken { public int X = \"text\"; }");

    var locking = await project.BuildAsync("new");

    await Assert.That(locking.Built).IsFalse();
    await Assert.That(locking.Output).Contains("CS0029");
    await Assert.That(project.ReadLocks().Count).IsEqualTo(0);
  }

  [Test]
  public async Task WhenAFileCannotBeWritten_TheOthersAreTakenBackAsync() {
    // B8: a file sits where the second message's folder belongs.
    using var project = await ContractLockProject.CreateAsync(CART + PAY);
    Directory.CreateDirectory(project.Locks);
    await File.WriteAllTextAsync(Path.Combine(project.Locks, "Shop.Pay"), "in the way");

    var locking = await project.BuildAsync("new");

    await Assert.That(locking.Built).IsFalse();
    await Assert.That(locking.Output).Contains("WHIZ225");
    await Assert.That(project.ReadLocks().Keys.ToArray()).IsEquivalentTo(["Shop.Pay"]);
  }

  [Test]
  public async Task TwoLocksAtOnce_WriteOneResultAsync() {
    // B9: two configurations of one project, built side by side.
    using var project = await ContractLockProject.CreateAsync(CART + PAY);

    var both = await Task.WhenAll(project.BuildAsync("new", "-c Debug"), project.BuildAsync("new", "-c Release"));

    await Assert.That(both[0].Built).IsTrue().Because(both[0].Output);
    await Assert.That(both[1].Built).IsTrue().Because(both[1].Output);
    await Assert.That(project.ReadLocks().Keys.ToArray()).IsEquivalentTo(["Shop.Cart/v1.json", "Shop.Pay/v1.json"]);
    await Assert.That((await project.BuildAsync()).Built).IsTrue();
  }

  [Test]
  public async Task AProjectForTwoFrameworks_LocksEachMessageOnceAsync() {
    // B9.
    using var project = await ContractLockProject.CreateAsync(CART + PAY, _twoFrameworks);

    var locking = await project.BuildAsync("new");

    await Assert.That(locking.Built).IsTrue().Because(locking.Output);
    await Assert.That(project.ReadLocks().Keys.ToArray()).IsEquivalentTo(["Shop.Cart/v1.json", "Shop.Pay/v1.json"]);
    await Assert.That((await project.BuildAsync()).Built).IsTrue();
  }

  [Test]
  public async Task AShapeThatDependsOnTheFramework_IsRefusedAsync() {
    // B9. A reader can't know which of the two wrote the message.
    using var project = await ContractLockProject.CreateAsync("""
        #if WINDOWS
        public record Cart([property: StreamId] Guid Id, decimal Total) : IEvent;
        #else
        public record Cart([property: StreamId] Guid Id, double Total) : IEvent;
        #endif
        """, _twoFrameworks);

    var locking = await project.BuildAsync("new");

    await Assert.That(locking.Built).IsFalse();
    // Refused by whichever build comes second: while writing when they ran together, or by the check when they didn't.
    await Assert.That(locking.Output.Contains("same shape in every target framework", StringComparison.Ordinal)
      || locking.Output.Contains("WHIZ210", StringComparison.Ordinal)).IsTrue().Because(locking.Output);
  }

  [Test]
  public async Task ALedgerWithFormerNames_IsCarriedOver_AndALaterRenameKeepsTheKeyAsync() {
    // G2, then D1 on top of it.
    const string pin = "aaaaaaaa-0000-0000-0000-000000000001";
    const string pinned = $"[PinnedId(\"{pin}\")] " + CART;
    using var project = await ContractLockProject.CreateAsync(pinned);
    var ledger = Path.Combine(project.Folder, ".whizbang", "pinned-type-ledger.json");
    Directory.CreateDirectory(Path.GetDirectoryName(ledger)!);
    await File.WriteAllTextAsync(ledger, _ledger(pin, "Shop.Cart", "Shop.Trolley"));

    var locking = await project.BuildAsync("new");
    await Assert.That(locking.Built).IsTrue().Because(locking.Output);
    await Assert.That(project.ReadLocks().Keys.ToArray()).IsEquivalentTo(["Shop.Cart/v1.json"]);
    await Assert.That(await File.ReadAllTextAsync(ledger)).Contains("Shop.Trolley").Because("its history stays where it is");

    await project.WriteAsync(pinned.Replace("record Cart", "record Basket", StringComparison.Ordinal));
    await File.WriteAllTextAsync(ledger, _ledger(pin, "Shop.Basket", "Shop.Trolley\", \"Shop.Cart"));
    var renamed = await project.BuildAsync();
    await Assert.That(renamed.Built).IsTrue().Because(renamed.Output);
  }

  private static string _ledger(string pin, string name, string formerNames) =>
    $$"""{ "version": 1, "types": [ { "pinnedId": "{{pin}}", "clrTypeName": "{{name}}", "kind": "event", "formerNames": ["{{formerNames}}"] } ] }""";

  [Test]
  public async Task ALockANewerVersionWrote_StopsTheBuildAndTheLock_AndIsLeftAloneAsync() {
    // G3.
    using var project = await ContractLockProject.CreateAsync(CART);
    await project.BuildAsync("new");
    var file = Path.Combine(project.Locks, "Shop.Cart", "v1.json");
    var newer = (await File.ReadAllTextAsync(file)).Replace("\"format\": 1", "\"format\": 2", StringComparison.Ordinal);
    await File.WriteAllTextAsync(file, newer);

    foreach (var mode in new[] { null, "new", "update" }) {
      var build = await project.BuildAsync(mode);
      await Assert.That(build.Built).IsFalse();
      await Assert.That(build.Output).Contains("WHIZ215").And.Contains("a newer version of Whizbang wrote it");
    }
    await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(newer);
  }

  [Test]
  public async Task ACleanCheckout_GivesTheSameVerdict_AndASecondBuildCompilesNothingAsync() {
    // G6.
    using var project = await ContractLockProject.CreateAsync(CART);
    await project.BuildAsync("new");
    await Assert.That((await project.BuildAsync()).Built).IsTrue();
    var assembly = Path.Combine(project.Folder, "obj", "Debug", $"net{Environment.Version.Major}.0", "App.dll");
    var compiled = File.GetLastWriteTimeUtc(assembly);

    var second = await project.BuildAsync();
    await Assert.That(second.Built).IsTrue().Because(second.Output);
    await Assert.That(File.GetLastWriteTimeUtc(assembly)).IsEqualTo(compiled).Because("nothing changed");

    foreach (var output in new[] { Path.Combine("obj", "Debug"), "bin" }) {
      Directory.Delete(Path.Combine(project.Folder, output), recursive: true);
    }
    var clean = await project.BuildAsync();
    await Assert.That(clean.Built).IsTrue().Because(clean.Output);
    await project.WriteAsync(CART_CHANGED);
    Directory.Delete(Path.Combine(project.Folder, "obj", "Debug"), recursive: true);
    await Assert.That((await project.BuildAsync()).Output).Contains("WHIZ210");
    await Assert.That((await project.BuildAsync()).Output).Contains("WHIZ210").Because("a build that failed is not up to date");
  }

  [Test]
  public async Task TheFoldersReadme_SaysWhatTheLocksAreAsync() {
    using var project = await ContractLockProject.CreateAsync(CART);
    await project.BuildAsync("new");

    var readme = await File.ReadAllTextAsync(Path.Combine(project.Folder, ".whizbang", "README.md"));

    await Assert.That(readme).Contains("contracts/").And.Contains("Commit").And.Contains("whizbang contracts lock");
  }

  [Test]
  public async Task ATypeThatRepresentsAnotherServicesMessage_IsCheckedAgainstTheSendersLock_AndNeverLockedAsync() {
    // #3373: with a copy of the lock, and with the sender's own file in another folder.
    using var sales = await ContractLockProject.CreateAsync(CART);
    await sales.BuildAsync("new");
    var lockFile = Path.Combine(sales.Locks, "Shop.Cart", "v1.json");
    const string reads = "[RepresentsMessage(\"Shop.Cart, App\")] public record Mine([property: StreamId] Guid Id, decimal Total) : IEvent;";
    const string cannot = "[RepresentsMessage(\"Shop.Cart, App\")] public record Mine([property: StreamId] Guid Id, int Total) : IEvent;";
    using var shipping = await ContractLockProject.CreateAsync(PAY + reads);
    var copy = Path.Combine(shipping.Folder, ".whizbang", "represented", "Shop.Cart", "v1.json");
    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
    File.Copy(lockFile, copy);

    var locking = await shipping.BuildAsync("new");
    await Assert.That(locking.Built).IsTrue().Because(locking.Output);
    await Assert.That(shipping.ReadLocks().Keys.ToArray()).IsEquivalentTo(["Shop.Pay/v1.json"]);

    await shipping.WriteAsync(PAY + cannot);
    var copied = await shipping.BuildAsync();
    await Assert.That(copied.Built).IsFalse();
    await Assert.That(copied.Output).Contains("WHIZ233").And.Contains("'Total' is int here, and the message has decimal");

    File.Move(copy, copy + ".unused");
    await Assert.That((await shipping.BuildAsync()).Built).IsTrue().Because("without a lock nothing is known about the message");
    var project = Path.Combine(shipping.Folder, "App.csproj");
    await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project)).Replace(
      "<ItemGroup>", $"<ItemGroup><WhizbangRepresentedContracts Include=\"{sales.Locks}/*/v*.json\" />", StringComparison.Ordinal));
    await Assert.That((await shipping.BuildAsync()).Output).Contains("WHIZ233");
  }

  [Test]
  public async Task ALockWithoutAMode_AsksForOne_AndWritesNothingAsync() {
    // B5.
    using var project = await ContractLockProject.CreateAsync(CART);

    var locking = await project.BuildAsync("true");

    await Assert.That(locking.Built).IsFalse();
    await Assert.That(locking.Output).Contains("WHIZ222");
    await Assert.That(project.ReadLocks().Count).IsEqualTo(0);
  }
}
