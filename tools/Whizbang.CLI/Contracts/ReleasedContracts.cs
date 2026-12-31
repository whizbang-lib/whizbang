// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
    await Task.CompletedTask.WaitAsync(cancellationToken);
    return ["unread", folder, sharedBranch ?? "", since ?? ""];
  }
}
