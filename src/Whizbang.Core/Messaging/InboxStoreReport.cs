// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// What an inbox store did that its caller acts on (#2958): the redelivery observations, when they were read, and how many
/// of the stored messages became work the receiving instance could claim now.
/// </summary>
/// <param name="Observations">The store's redelivery observations; empty when they were not read.</param>
/// <param name="WorkForInstance">
/// How many stored messages became work the receiving instance could claim now: new rows that were not settled on
/// receive, deduplicated or refused, and, with ownership by map, only those in a partition the instance owns. Null when
/// the store cannot say, which the caller treats as work: only a store that reported none lets the receiver leave its
/// claim loop asleep, since the store rang the partition's owner for any new stream and the owner's pull source finds the
/// work if that ring is lost.
/// </param>
/// <docs>fundamentals/work-coordinator/claim-loop#what-wakes-the-claim-loop</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerWakeTests.cs</tests>
public sealed record InboxStoreReport(IReadOnlyList<InboxRedeliveryObservation> Observations, int? WorkForInstance);
