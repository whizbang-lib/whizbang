// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Workers;

/// <summary>
/// The schedule occurrences whose delivery failed in this process, each with the attempt that failed (#3364). A failed
/// occurrence stays leased until its failure is flushed, and until then a later drain of its stream fetches it again
/// (#3421): the same row on the same attempt. That fetch must not deliver it, because the retry belongs to the next
/// claim, after the backoff the failure's write sets, and an at-most-once occurrence is never delivered again at all.
/// The attempt number tells the two apart with no write and no read: a claim is what counts an attempt, so a row seen
/// again on the attempt that failed has not been claimed since, and a row seen on a later attempt is its retry.
/// </summary>
/// <remarks>
/// Bounded: the oldest entries are evicted at capacity, far older than any failure still waiting for its flush. An
/// entry is dropped when its retry is seen; one whose row never comes back (parked, dead-lettered, or claimed by
/// another instance) is what the bound is for. The memory is this process's: it does not survive a restart, and it is
/// a guard for the window, not the window's fix (#3421).
/// </remarks>
/// <param name="capacity">How many failed deliveries are remembered before the oldest are evicted.</param>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FailedDeliveryMemoTests.cs</tests>
internal sealed class FailedDeliveryMemo(int capacity = FailedDeliveryMemo.DEFAULT_CAPACITY) {
  internal const int DEFAULT_CAPACITY = 10_000;

  private readonly ConcurrentDictionary<Guid, int> _failedAttempt = new();
  private readonly ConcurrentQueue<Guid> _order = new();
  private readonly int _capacity = capacity > 0 ? capacity : DEFAULT_CAPACITY;

  /// <summary>How many failed deliveries are remembered.</summary>
  internal int Count => _failedAttempt.Count;

  /// <summary>Remembers that the delivery of <paramref name="messageId"/> failed on <paramref name="attempt"/>.</summary>
  /// <param name="messageId">The occurrence's message id.</param>
  /// <param name="attempt">The row's attempt number when its delivery failed.</param>
  internal void Remember(Guid messageId, int attempt) {
    if (_failedAttempt.TryAdd(messageId, attempt)) {
      _order.Enqueue(messageId);
      // The order is what is bounded: it also holds the ids of entries already dropped, so it bounds the map with it.
      while (_order.Count > _capacity) {
        // A dequeue another thread won leaves nothing to remove here, and the count it lowered ends the loop.
        _ = _order.TryDequeue(out var oldest);
        _failedAttempt.TryRemove(oldest, out _);
      }
      return;
    }
    _failedAttempt[messageId] = attempt;
  }

  /// <summary>
  /// Whether <paramref name="messageId"/> is seen again on the attempt whose delivery failed, so it is not delivered.
  /// Seen on any other attempt it is the retry: the entry is dropped and the answer is no.
  /// </summary>
  /// <param name="messageId">The occurrence's message id.</param>
  /// <param name="attempt">The attempt number of the row as fetched.</param>
  /// <returns><see langword="true"/> when the row is the failed attempt fetched again.</returns>
  internal bool IsTheAttemptThatFailed(Guid messageId, int attempt) {
    if (!_failedAttempt.TryGetValue(messageId, out var failedAttempt)) {
      return false;
    }
    if (failedAttempt == attempt) {
      return true;
    }
    _failedAttempt.TryRemove(messageId, out _);
    return false;
  }
}
