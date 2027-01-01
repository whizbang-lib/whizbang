// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Keeps a learned name (<see cref="LearnedMessageNames"/>) in the host's store before the first message under it is stored
/// there. Each worker that stores messages has its own: two hosts can share a process, and what it learned, but not a store.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:AnEventAnotherServiceRenamed_IsStoredLive_AndItsNameIsKeptFirstAsync</tests>
internal sealed class LearnedNameKeeper {
  private readonly ConcurrentDictionary<string, bool> _kept = new(StringComparer.Ordinal);

  /// <summary>Keeps the learned names among <paramref name="messages"/> that this host's store doesn't have yet.</summary>
  /// <param name="messages">The messages about to be stored.</param>
  /// <param name="workCoordinator">The store.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <remarks>A name counts as kept once the store has it: a failure fails the messages too, and the next ones try again.</remarks>
  public async Task KeepAsync(IReadOnlyCollection<InboxMessage> messages, IWorkCoordinator workCoordinator, CancellationToken ct) {
    if (LearnedMessageNames.Registered.IsEmpty) {
      return;
    }
    var names = messages.Select(static message => message.MessageType).Distinct(StringComparer.Ordinal)
      .Select(LearnedMessageNames.Registered.Find).OfType<LearnedMessageName>()
      .Where(name => !_kept.ContainsKey(name.Name)).ToList();
    if (names.Count == 0) {
      return;
    }
    await workCoordinator.KeepLearnedMessageNamesAsync(names, ct).ConfigureAwait(false);
    foreach (var name in names) {
      _kept[name.Name] = true;
    }
  }
}
