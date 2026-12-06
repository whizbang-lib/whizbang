// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>A message the inbox store refused, and why.</summary>
internal readonly record struct RefusedInboxMessage(InboxMessage Message, Exception Error);

/// <summary>What a store did with a delivery: the redelivery observations of what it stored, and what it refused.</summary>
internal readonly record struct InboxStoreOutcome(
    IReadOnlyList<InboxRedeliveryObservation> Observations,
    IReadOnlyList<RefusedInboxMessage> Refused);

/// <summary>Stub for #2871: isolates nothing yet.</summary>
internal static class InboxStoreIsolation {
  internal static async Task<InboxStoreOutcome> StoreAsync(
      Func<InboxMessage[], CancellationToken, Task<IReadOnlyList<InboxRedeliveryObservation>>> store,
      InboxMessage[] messages,
      CancellationToken cancellationToken) {
    var observations = await store(messages, cancellationToken).ConfigureAwait(false);
    return new InboxStoreOutcome(observations, []);
  }

  internal static bool IsElementRefusal(Exception exception) => exception is null;
}
