// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.CLI.Contracts;
using Whizbang.Generators.Contracts;

namespace Whizbang.CLI.Component.Tests.Contracts;

/// <summary>
/// The CI check in real Git repositories: scenario rows C1 to C3 and C6 to C12 of message contract locking.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>tools/Whizbang.CLI/Contracts/ReleasedContracts.cs</code-under-test>
public class ReleasedContractsTests {
  private const string CART_1 = "src/App/.whizbang/contracts/Shop.Cart/v1.json";
  private const string CART_2 = "src/App/.whizbang/contracts/Shop.Cart/v2.json";

  [Test]
  public async Task ANewVersion_PassesAsync() {
    // C1 and A3.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.GitAsync("switch --quiet --create topic");
    repository.Write(CART_2, _cart(2, "Coupon"));
    await repository.CommitAsync();

    await Assert.That(await repository.CheckAsync()).IsEqualTo("");
  }

  [Test]
  public async Task AReleasedFileEdited_FailsAsync() {
    // C7 and C8: the build passes, because the code was changed along with it.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.GitAsync("switch --quiet --create topic");
    repository.Write(CART_1, _cart(1, "Coupon"));
    await repository.CommitAsync();

    await Assert.That(await repository.CheckAsync()).IsEqualTo($"{CART_1}: version 1 of 'Shop.Cart' is released and was changed: added 'Coupon' (string). Restore the file and add a new version.");
  }

  [Test]
  public async Task AReleasedFileEdited_IsFoundBeforeItIsCommittedAsync() {
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Write(CART_1, _cart(1, "Coupon"));

    await Assert.That(await repository.CheckAsync()).Contains("is released and was changed");
  }

  [Test]
  public async Task OnlyALabelChanged_FailsTooAsync() {
    // The reason a version was released with is part of the record.
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Write(CART_1, _cart(1, null, reason: "Another reason"));

    await Assert.That(await repository.CheckAsync()).Contains("is released and was changed: its reason, type or pinned id");
  }

  [Test]
  public async Task AReleasedFileDeleted_FailsAsync() {
    // C7.
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Delete(CART_1);
    await repository.CommitAsync();

    await Assert.That(await repository.CheckAsync()).IsEqualTo($"{CART_1}: version 1 of 'Shop.Cart' is released and is gone. Restore the file.");
  }

  [Test]
  public async Task AReleasedFileRenumbered_FailsAsync() {
    // C7: the content went to another version's name.
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Delete(CART_1);
    repository.Write(CART_2, _cart(2, null));

    await Assert.That(await repository.CheckAsync()).Contains("version 1 of 'Shop.Cart' is released and is gone");
  }

  [Test]
  public async Task ALockThatMovedWithItsMessage_PassesAsync() {
    // D1: a message moved to another project takes its history along.
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Delete(CART_1);
    repository.Write("src/Contracts/.whizbang/contracts/Shop.Cart/v1.json", _cart(1, null));
    await repository.CommitAsync();

    await Assert.That(await repository.CheckAsync()).IsEqualTo("");
  }

  [Test]
  public async Task LineEndingsAndFormatting_AreNoChangeAsync() {
    // C12.
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Write(CART_1, _cart(1, null).Replace("\n", "\r\n").Replace("  ", "\t"));

    await Assert.That(await repository.CheckAsync()).IsEqualTo("");
  }

  [Test]
  public async Task AReleasedFileThatCanNoLongerBeRead_FailsAsync() {
    // C5.
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Write(CART_1, "<<<<<<< HEAD");

    await Assert.That(await repository.CheckAsync()).Contains("version 1 of 'Shop.Cart' is released and can no longer be read");
  }

  [Test]
  public async Task AVersionReleasedAfterThisBranchBegan_IsNoLossAsync() {
    // The branch is only behind.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.GitAsync("switch --quiet --create topic");
    await repository.CommitAsync();
    await repository.ReleaseAsync(() => repository.Write(CART_2, _cart(2, "Coupon")));
    await repository.GitAsync("switch --quiet topic");

    await Assert.That(await repository.CheckAsync()).IsEqualTo("");
  }

  [Test]
  public async Task AVersionAnotherBranchReleasedFirst_FailsBeforeTheMergeAsync() {
    // C2 and C11: both made a version 2, and the other one is released now. C3: the same version 2 is no conflict.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.GitAsync("switch --quiet --create topic");
    repository.Write(CART_2, _cart(2, "Discount"));
    await repository.CommitAsync();
    await repository.ReleaseAsync(() => repository.Write(CART_2, _cart(2, "Coupon")));
    await repository.GitAsync("switch --quiet topic");

    await Assert.That(await repository.CheckAsync()).Contains("version 2 of 'Shop.Cart' is released and was changed");

    repository.Write(CART_2, _cart(2, "Coupon"));
    await Assert.That(await repository.CheckAsync()).IsEqualTo("");
  }

  [Test]
  public async Task RebasedOrSquashedHistory_GivesTheSameAnswerAsync() {
    // C6: content is compared, not commits.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.GitAsync("switch --quiet --create topic");
    repository.Write(CART_1, _cart(1, "Coupon"));
    await repository.CommitAsync();
    repository.Write(CART_1, _cart(1, null));
    await repository.CommitAsync();
    await Assert.That(await repository.CheckAsync()).IsEqualTo("");

    await repository.GitAsync("reset --quiet --soft origin/main");
    await Assert.That(await repository.CheckAsync()).IsEqualTo("");
  }

  [Test]
  public async Task OnTheSharedBranchItself_TheLastChangeIsCheckedAsync() {
    // C9: a release reverted there would otherwise be compared with itself.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.ReleaseAsync(() => repository.Delete(CART_1));

    await Assert.That(await repository.CheckAsync()).Contains("version 1 of 'Shop.Cart' is released and is gone");
  }

  [Test]
  public async Task AReleaseTheSharedBranchLost_IsNamedOnEveryBranchThatStillHasItAsync() {
    // C9.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.GitAsync("switch --quiet --create topic");
    await repository.CommitAsync();
    await repository.ReleaseAsync(() => repository.Delete(CART_1));
    await repository.GitAsync("switch --quiet topic");

    await Assert.That(await repository.CheckAsync()).IsEqualTo($"{CART_1}: version 1 of 'Shop.Cart' was released and is gone from origin/main. Restore it there.");
  }

  [Test]
  public async Task AForcedPush_IsFoundFromTheTipBeforeItAsync() {
    // C9: only the pushed-over commit knows what was released.
    using var repository = await Repository.WithReleasedCartAsync();
    var before = await repository.ReadAsync("rev-parse HEAD");
    await repository.GitAsync("switch --quiet --orphan rewritten");
    repository.Write("README.md", "new history");
    await repository.CommitAsync();
    await repository.GitAsync("push --quiet --force origin rewritten:main");
    await repository.GitAsync("fetch --quiet origin");

    await Assert.That(await repository.CheckAsync(since: before)).Contains("version 1 of 'Shop.Cart' is released and is gone");
    await Assert.That(await repository.CheckAsync(since: new string('1', 40))).Contains("is not in this clone");
    await Assert.That(await repository.CheckAsync(since: new string('0', 40))).IsEqualTo("").Because("that is how CI says there was no tip before");
  }

  [Test]
  public async Task ADetachedHead_IsCheckedLikeAnyOtherAsync() {
    // C10: CI checks out commits, not branches.
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Write(CART_1, _cart(1, "Coupon"));
    await repository.CommitAsync();
    await repository.GitAsync("checkout --quiet --detach");

    await Assert.That(await repository.CheckAsync()).Contains("is released and was changed");
  }

  [Test]
  public async Task AShallowClone_FailsAndSaysWhyAsync() {
    // C10.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.CommitAsync();
    await repository.GitAsync("push --quiet origin main");
    var clone = await repository.CloneAsync("--depth 1");

    await Assert.That(string.Join("; ", await ReleasedContracts.CheckAsync(clone, null, null, CancellationToken.None))).Contains("fetch-depth: 0");
  }

  [Test]
  public async Task AShallowCloneThatReachesWhereTheBranchBegan_IsEnoughAsync() {
    // What is missing is older than everything compared.
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.CommitAsync();
    await repository.GitAsync("push --quiet origin main");
    await repository.GitAsync("switch --quiet --create topic");
    repository.Delete(CART_1);
    await repository.CommitAsync();
    await repository.CommitAsync();
    await repository.GitAsync("push --quiet origin topic");

    var enough = await repository.CloneAsync("--depth 3 --no-single-branch --branch topic");
    await Assert.That(string.Join("; ", await ReleasedContracts.CheckAsync(enough, null, null, CancellationToken.None)))
      .IsEqualTo($"{CART_1}: version 1 of 'Shop.Cart' is released and is gone. Restore the file.");
    Directory.Delete(enough, recursive: true);
    var tooLittle = await repository.CloneAsync("--depth 2 --no-single-branch --branch topic");
    await Assert.That(string.Join("; ", await ReleasedContracts.CheckAsync(tooLittle, null, null, CancellationToken.None))).Contains("fetch-depth: 0");
  }

  [Test]
  public async Task WithoutASharedBranch_ItFailsAndSaysWhyAsync() {
    // C10.
    using var repository = await Repository.WithReleasedCartAsync();

    await Assert.That(await repository.CheckAsync(sharedBranch: "release")).Contains("'release' can't be found");
    await repository.GitAsync("remote remove origin");
    await Assert.That(await repository.CheckAsync()).Contains("no remote");
  }

  [Test]
  public async Task OutsideARepository_ItFailsAndSaysWhyAsync() {
    // C10.
    var folder = Directory.CreateTempSubdirectory("whizbang-no-git-").FullName;
    try {
      await Assert.That(string.Join("; ", await ReleasedContracts.CheckAsync(folder, null, null, CancellationToken.None))).Contains("not a Git repository");
    } finally {
      Directory.Delete(folder, recursive: true);
    }
  }

  [Test]
  public async Task ANamedBranch_IsTheOneComparedWithAsync() {
    using var repository = await Repository.WithReleasedCartAsync();
    await repository.GitAsync("push --quiet origin main:release/next");
    repository.Write(CART_2, _cart(2, "Coupon"));
    await repository.CommitAsync();
    await repository.GitAsync("push --quiet origin main");
    repository.Write(CART_2, _cart(2, "Discount"));
    await repository.CommitAsync();

    await Assert.That(await repository.CheckAsync(sharedBranch: "release/next")).IsEqualTo("").Because("version 2 only reached main");
    await Assert.That(await repository.CheckAsync(sharedBranch: "origin/release/next")).IsEqualTo("");
    await Assert.That(await repository.CheckAsync()).Contains("version 2 of 'Shop.Cart' is released and was changed");
  }

  [Test]
  public async Task FromAFolderBelowTheRoot_TheWholeRepositoryIsCheckedAsync() {
    using var repository = await Repository.WithReleasedCartAsync();
    repository.Delete(CART_1);
    repository.Write("src/Other/readme.txt", "x");

    await Assert.That(string.Join("; ", await ReleasedContracts.CheckAsync(Path.Combine(repository.Folder, "src", "Other"), null, null, CancellationToken.None)))
      .Contains("is released and is gone");
  }

  private static string _cart(int version, string? field, string reason = "Because") => new MessageContractLock(
    "Shop.Cart", version, "Shop.Cart", null, [reason],
    new("event", field is null ? [new("Total", "decimal")] : [new(field, "string"), new("Total", "decimal")], [])).ToJson();

  /// <summary>A repository with a shared one named origin, whose main branch is where versions are released.</summary>
  private sealed class Repository : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("whizbang-released-").FullName;

    public string Folder => Path.Combine(_root, "work");

    public static async Task<Repository> WithReleasedCartAsync() {
      var repository = new Repository();
      Directory.CreateDirectory(repository.Folder);
      await repository.GitAsync($"init --quiet --bare --initial-branch=main \"{repository._root}/origin.git\"");
      await repository.GitAsync("init --quiet --initial-branch=main");
      await repository.GitAsync($"remote add origin \"{repository._root}/origin.git\"");
      repository.Write("README.md", "start");
      await repository.CommitAsync();
      await repository.ReleaseAsync(() => repository.Write(CART_1, _cart(1, null)));
      return repository;
    }

    public void Write(string file, string text) {
      var path = Path.Combine(Folder, file);
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      File.WriteAllText(path, text);
    }

    public void Delete(string file) => File.Delete(Path.Combine(Folder, file));

    public async Task CommitAsync() {
      await GitAsync("add --all");
      await GitAsync("-c user.name=Test -c user.email=test@example.invalid -c commit.gpgsign=false commit --quiet --allow-empty --message change");
    }

    public async Task ReleaseAsync(Action change) {
      await GitAsync("switch --quiet main");
      change();
      await CommitAsync();
      await GitAsync("push --quiet --set-upstream origin main");
    }

    public async Task<string> CloneAsync(string arguments) {
      var clone = Path.Combine(_root, "clone");
      await GitAsync($"clone --quiet {arguments} \"file://{_root}/origin.git\" \"{clone}\"");
      return clone;
    }

    public async Task<string> CheckAsync(string? sharedBranch = null, string? since = null) =>
      string.Join("; ", await ReleasedContracts.CheckAsync(Folder, sharedBranch, since, CancellationToken.None));

    public Task<string> GitAsync(string arguments) => ReadAsync(arguments);

    public async Task<string> ReadAsync(string arguments) {
      var start = new ProcessStartInfo("git", arguments) {
        WorkingDirectory = Folder,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
      };
      using var git = Process.Start(start)!;
      var output = git.StandardOutput.ReadToEndAsync();
      var error = await git.StandardError.ReadToEndAsync();
      await git.WaitForExitAsync();
      return git.ExitCode == 0 ? (await output).Trim() : throw new InvalidOperationException($"git {arguments}: {error}");
    }

    public void Dispose() {
      // Git marks its objects read-only, which stops a delete on Windows.
      foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) {
        File.SetAttributes(file, FileAttributes.Normal);
      }
      Directory.Delete(_root, recursive: true);
    }
  }
}
