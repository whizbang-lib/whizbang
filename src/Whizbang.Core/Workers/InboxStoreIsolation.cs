// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Text.Json;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>A message the inbox store refused, and why.</summary>
/// <param name="Message">The refused message, as the consumer built it.</param>
/// <param name="Error">The failure the store raised for the part of the delivery that held only this message.</param>
internal readonly record struct RefusedInboxMessage(InboxMessage Message, Exception Error);

/// <summary>What a store did with a delivery: the redelivery observations of what it stored, and what it refused.</summary>
/// <param name="Observations">The observations every stored part returned, in the delivery's order.</param>
/// <param name="Refused">The messages the store refused, each with the failure it raised for it.</param>
internal readonly record struct InboxStoreOutcome(
    IReadOnlyList<InboxRedeliveryObservation> Observations,
    IReadOnlyList<RefusedInboxMessage> Refused);

/// <summary>
/// The inbox store's fallback for a delivery the store refuses because of what one of its messages holds (#2871).
/// </summary>
/// <remarks>
/// <para>
/// The store is one statement per delivery, so one message it cannot store (a type name longer than its column, an
/// event flag name no <c>EventFlags</c> value has, a value that is not the type its column needs) fails the whole
/// delivery, and the transport redelivers all of it, forever. The delivery is still stored in that one call: only when
/// the call fails with a failure caused by a message is it split in halves and each half stored, until each refused
/// message stands alone. The rest is stored, in the delivery's order, and the refused messages are returned for the
/// caller to give dead-letter custody.
/// </para>
/// <para>
/// A failure that says nothing about the messages (a deadlock, a lost connection, a missing function) is never split:
/// it would refuse every message, and the transport's retry of the whole delivery is the right answer to it. That
/// holds while splitting too, so a part stored before such a failure is a duplicate the store absorbs on redelivery.
/// </para>
/// </remarks>
/// <docs>messaging/transports/transport-consumer#a-message-the-store-refuses</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxStoreIsolationTests.cs</tests>
internal static class InboxStoreIsolation {
  // SQLSTATE classes that describe the data a statement was given: data exception and integrity constraint violation.
  private const string DATA_EXCEPTION_CLASS = "22";
  private const string INTEGRITY_CONSTRAINT_CLASS = "23";

  /// <summary>
  /// Stores <paramref name="messages"/> in one call and, only when that call fails because of a message, stores the
  /// rest without the message(s) the store refuses.
  /// </summary>
  /// <param name="store">One store call for the messages it is given.</param>
  /// <param name="messages">The delivery.</param>
  /// <param name="cancellationToken">Cancels the store.</param>
  /// <returns>The observations of what was stored, and the refused messages.</returns>
  /// <exception cref="Exception">A failure not caused by a message, as the store raised it.</exception>
  internal static async Task<InboxStoreOutcome> StoreAsync(
      Func<InboxMessage[], CancellationToken, Task<IReadOnlyList<InboxRedeliveryObservation>>> store,
      InboxMessage[] messages,
      CancellationToken cancellationToken) {
    try {
      return new InboxStoreOutcome(await store(messages, cancellationToken).ConfigureAwait(false), []);
    } catch (Exception ex) when (IsElementRefusal(ex)) {
      var observations = new List<InboxRedeliveryObservation>();
      var refused = new List<RefusedInboxMessage>();
      await _isolateAsync(store, messages, ex, observations, refused, cancellationToken).ConfigureAwait(false);
      return new InboxStoreOutcome(observations, refused);
    }
  }

  /// <summary>
  /// Whether a store failure was caused by what a message holds: a SQLSTATE of the data exception (22) or integrity
  /// constraint (23) class anywhere in the chain, a message refused before any SQL for an empty stream id, or a
  /// message that could not be written as JSON.
  /// </summary>
  /// <param name="exception">The store failure.</param>
  /// <returns>True when splitting the delivery can find the message that caused it.</returns>
  internal static bool IsElementRefusal(Exception exception) {
    for (var e = exception; e is not null; e = e.InnerException) {
      switch (e) {
        case EmptyStreamIdException or JsonException:
          return true;
        case DbException { SqlState: { Length: 5 } state }
            when state.StartsWith(DATA_EXCEPTION_CLASS, StringComparison.Ordinal)
              || state.StartsWith(INTEGRITY_CONSTRAINT_CLASS, StringComparison.Ordinal):
          return true;
      }
    }
    return false;
  }

  // A part that failed because of a message: one message is refused, more are split and each half stored.
  private static async Task _isolateAsync(
      Func<InboxMessage[], CancellationToken, Task<IReadOnlyList<InboxRedeliveryObservation>>> store,
      InboxMessage[] part,
      Exception failure,
      List<InboxRedeliveryObservation> observations,
      List<RefusedInboxMessage> refused,
      CancellationToken cancellationToken) {
    if (part.Length == 1) {
      refused.Add(new RefusedInboxMessage(part[0], failure));
      return;
    }
    var middle = part.Length / 2;
    foreach (var half in (InboxMessage[][])[part[..middle], part[middle..]]) {
      try {
        observations.AddRange(await store(half, cancellationToken).ConfigureAwait(false));
      } catch (Exception ex) when (IsElementRefusal(ex)) {
        await _isolateAsync(store, half, ex, observations, refused, cancellationToken).ConfigureAwait(false);
      }
    }
  }
}
