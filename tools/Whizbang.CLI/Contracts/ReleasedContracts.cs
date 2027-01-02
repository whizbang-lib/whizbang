// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Generators.Contracts;

namespace Whizbang.CLI.Contracts;

/// <summary>
/// The CI check of message contract locking: every lock file that reached the shared branch is still there, saying what it
/// said. What can't be compared is a finding too, so the check never passes because it saw too little.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.CLI.Component.Tests/Contracts/ReleasedContractsTests.cs</tests>
internal static class ReleasedContracts {
  /// <summary>Everything wrong with the released locks in the repository around <paramref name="folder"/>.</summary>
  /// <param name="folder">A folder in the repository.</param>
  /// <param name="sharedBranch">The branch a version is released by reaching, or null for the remote's own.</param>
  /// <param name="since">A commit whose locks must also still be there, such as the branch's tip before a push, or null.</param>
  /// <param name="cancellationToken">Stops the check.</param>
  /// <returns>One line for each finding; none when every released lock is as it was.</returns>
  public static async Task<IReadOnlyList<string>> CheckAsync(string folder, string? sharedBranch, string? since, CancellationToken cancellationToken) {
    if (await GitRepository.FindAsync(folder, cancellationToken) is not { } git) {
      return [$"{folder} is not a Git repository, or git can't be run, so released message contract versions can't be checked."];
    }
    var (branch, problem) = await git.FindSharedBranchAsync(sharedBranch, cancellationToken);
    if (branch is null) {
      return [problem];
    }
    var tip = (await git.CommitAsync(branch, cancellationToken))!;
    if (await _isCutOffAsync(git, tip, cancellationToken)) {
      return ["this clone's history ends before the commits that have to be compared, so released message contract versions can't be checked. Fetch all of it (with actions/checkout, fetch-depth: 0)."];
    }
    var check = new Check(git, cancellationToken);
    if ((await git.ReadAsync(["merge-base", "HEAD", tip], cancellationToken))?.Trim() is { } began) {
      await check.StillThereAsync(began);
      await check.NotLostAsync(began, tip, branch);
    } else {
      check.Found.Add($"this branch and {branch} have no commit in common, so released message contract versions can't be checked.");
    }
    if (await git.CommitAsync("HEAD", cancellationToken) == tip && await git.CommitAsync("HEAD^1", cancellationToken) is { } previous) {
      // On the shared branch itself, what it held before its last change is what was released.
      await check.StillThereAsync(previous);
    }
    // A version another branch released first, which this one also has.
    await check.UnchangedAsync(tip);
    if (since?.Any(static c => c != '0') == true) { // All zeros is how CI says there was no commit before.
      if (await git.CommitAsync(since, cancellationToken) is { } before) {
        await check.StillThereAsync(before);
      } else {
        check.Found.Add($"commit {since} is not in this clone, so the message contract versions released at it can't be checked. Fetch it.");
      }
    }
    return check.Found;
  }

  /// <summary>
  /// Whether a shallow clone ends inside what is compared: at a commit made since this branch and the shared one parted, or at
  /// the shared branch's own last commit, whose predecessor is then missing. Ending any earlier leaves nothing out.
  /// </summary>
  private static async Task<bool> _isCutOffAsync(GitRepository git, string tip, CancellationToken cancellationToken) {
    var path = (await git.ReadAsync(["rev-parse", "--git-path", "shallow"], cancellationToken))!.Trim();
    var file = Path.GetFullPath(path, git.Root);
    if (!File.Exists(file)) {
      return false;
    }
    var ends = (await File.ReadAllLinesAsync(file, cancellationToken)).ToHashSet(StringComparer.Ordinal);
    var began = (await git.ReadAsync(["merge-base", "HEAD", tip], cancellationToken))?.Trim();
    var head = await git.CommitAsync("HEAD", cancellationToken);
    if (began is null || (head == tip && ends.Contains(tip))) {
      return true;
    }
    var since = await git.ReadAsync(["rev-list", "HEAD", tip, "--not", began], cancellationToken) ?? "";
    return since.Split('\n').Any(ends.Contains);
  }

  // The lock files of every project in the repository.
  private const string LOCK_FILES = ":(glob)**/.whizbang/contracts/*/v*.json";

  /// <summary>One check: what was found, and the files it was found in, each reported once.</summary>
  private sealed class Check(GitRepository git, CancellationToken cancellationToken) {
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    public List<string> Found { get; } = [];

    /// <summary>Finds each lock of <paramref name="commit"/> that is changed or gone in the working tree.</summary>
    public async Task StillThereAsync(string commit) {
      foreach (var (isGone, file) in await _differencesAsync(commit)) {
        if (isGone) {
          await _goneAsync(commit, file, null, "is released and is gone. Restore the file.");
        } else {
          await _changedAsync(commit, file);
        }
      }
    }

    /// <summary>Finds each lock of <paramref name="commit"/> that the working tree also has, saying something else.</summary>
    public async Task UnchangedAsync(string commit) {
      foreach (var (_, file) in (await _differencesAsync(commit)).Where(static d => !d.IsGone)) {
        await _changedAsync(commit, file);
      }
    }

    /// <summary>Finds each lock the shared branch had at <paramref name="began"/> and no longer has.</summary>
    public async Task NotLostAsync(string began, string tip, string branch) {
      foreach (var (_, file) in (await _differencesAsync(began, tip)).Where(static d => d.IsGone)) {
        await _goneAsync(began, file, tip, $"was released and is gone from {branch}. Restore it there.");
      }
    }

    /// <summary>The lock files that differ from a commit to another, or to the working tree.</summary>
    private async Task<List<(bool IsGone, string File)>> _differencesAsync(params string[] commits) {
      var listed = await git.ReadAsync(["diff", "--name-status", "--no-renames", "--diff-filter=DMT", "-z", .. commits, "--", LOCK_FILES], cancellationToken);
      var parts = (listed ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries);
      return [.. parts.Chunk(2).Select(static pair => (pair[0] == "D", pair[1]))];
    }

    private async Task _changedAsync(string commit, string file) {
      var before = await _readAsync(commit, file);
      var after = MessageContractLock.Parse(await File.ReadAllTextAsync(Path.Combine(git.Root, file), cancellationToken), out _);
      if (before?.Equals(after) != false || !_reported.Add(file)) {
        return;
      }
      if (after is null) {
        Found.Add($"{_named(file, before)} is released and can no longer be read. Restore the file.");
        return;
      }
      var changes = MessageContractDifferences.Between(before.Shape, after.Shape);
      var what = changes.Count == 0 ? "its reason, type or pinned id" : string.Join("; ", changes);
      Found.Add($"{_named(file, before)} is released and was changed: {what}. Restore the file and add a new version.");
    }

    /// <summary>Reports a file that is gone, unless its lock moved elsewhere unchanged, as it does with a message that moves.</summary>
    private async Task _goneAsync(string commit, string file, string? to, string what) {
      if (await _readAsync(commit, file) is { } lost && !await _isKeptAsync(lost, to) && _reported.Add(file)) {
        Found.Add($"{_named(file, lost)} {what}");
      }
    }

    private async Task<bool> _isKeptAsync(MessageContractLock lost, string? commit) {
      IReadOnlyList<string> list = commit is null
        ? ["ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", LOCK_FILES]
        : ["ls-tree", "-r", "--name-only", "-z", commit];
      var name = $"/v{lost.Version}.json";
      var files = (await git.ReadAsync(list, cancellationToken) ?? "").Split('\0')
        .Where(file => file.EndsWith(name, StringComparison.Ordinal) && MessageContractPaths.IsLockPath(file));
      return await files.ToAsyncEnumerable().AnyAsync(async (file, _) => lost.Equals(await _readAsync(commit, file)), cancellationToken);
    }

    /// <summary>The lock in a file, at a commit or in the working tree, or null when there is none to read.</summary>
    private async Task<MessageContractLock?> _readAsync(string? commit, string file) {
      var text = commit is null ? await _textAsync(file) : await git.ReadAsync(["show", $"{commit}:{file}"], cancellationToken);
      return text is null ? null : MessageContractLock.Parse(text, out _);
    }

    private async Task<string?> _textAsync(string file) {
      var path = Path.Combine(git.Root, file);
      return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : null;
    }

    private static string _named(string file, MessageContractLock contractLock) =>
      $"{file}: version {contractLock.Version} of '{contractLock.Message}'";
  }
}
