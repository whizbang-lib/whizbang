// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// Hands an inbox row's failure to the failure channel with the row still held by this process (#3421). The row stays
/// leased until the failure is stored, and a drain of its stream returns every leased row that is not held, so a row let
/// go at the hand-over was dispatched again at once, on the attempt that had just failed, with no backoff.
/// </summary>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxFailurePendingHoldTests.cs</tests>
internal static class InboxFailureHold {
  /// <summary>
  /// Holds <paramref name="messageId"/> until its failure lands, then runs <paramref name="enqueue"/>. A failure the
  /// channel refuses will never land, so the row is let go and the refusal is thrown.
  /// </summary>
  /// <param name="rows">The rows this process holds.</param>
  /// <param name="messageId">The row that failed.</param>
  /// <param name="enqueue">Hands the failure to the failure channel.</param>
  /// <returns>A task that completes once the channel took the failure.</returns>
  internal static async ValueTask EnqueueAsync(IInboxChannelWriter rows, Guid messageId, Func<ValueTask> enqueue) {
    // Held before the hand-over: the flush can land first otherwise, and nothing would let the row go.
    var letGo = !rows.HoldUntilFailureLands(messageId);
    try {
      await enqueue().ConfigureAwait(false);
    } catch {
      letGo = true;
      throw;
    } finally {
      if (letGo) {
        rows.RemoveInFlight(messageId);
      }
    }
  }
}
