// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3087: what one digest-epoch closure statement did: the epochs it closed, and the lanes it found blocked by an unsettled
/// event in their next epoch. A maintenance cycle (<see cref="DigestEpochClosureCycle"/>) passes the blocked lanes to its
/// later statements, so each is read once per cycle; the next cycle tries them again.
/// </summary>
/// <param name="Closed">Epochs closed, or <c>-1</c> for engines without the substrate.</param>
/// <param name="BlockedLanes">The lanes whose next epoch the statement read and found holding an unsettled event.</param>
/// <docs>resilience/stream-integrity#sealing</docs>
public sealed record DigestEpochClosure(int Closed, IReadOnlyList<Guid> BlockedLanes);
