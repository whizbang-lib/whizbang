// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Interface for writing inbox work to a processing channel.
/// Mirrors IWorkChannelWriter pattern — callers check IsInFlight before writing,
/// RemoveInFlight after completion is acknowledged by DB.
/// </summary>
/// <docs>messaging/inbox-pattern</docs>
/// <tests>tests/Whizbang.Core.Integration.Tests/WorkCoordinatorStrategyChannelIntegrationTests.cs</tests>
public interface IInboxChannelWriter {
  /// <summary>Gets the channel reader for consumers (InboxDispatchWorker).</summary>
  ChannelReader<InboxWork> Reader { get; }

  /// <summary>Asynchronously writes inbox work to the channel.</summary>
  ValueTask WriteAsync(InboxWork work, CancellationToken ct = default);

  /// <summary>Attempts to write inbox work to the channel synchronously.</summary>
  bool TryWrite(InboxWork work);

  /// <summary>Returns true if the message is currently in-flight (queued or being processed).</summary>
  bool IsInFlight(Guid messageId);

  /// <summary>Removes a message from in-flight tracking after completion is acknowledged by DB.</summary>
  void RemoveInFlight(Guid messageId);

  /// <summary>Returns true if the message has been in-flight long enough to need a lease renewal.</summary>
  bool ShouldRenewLease(Guid messageId);

  /// <summary>
  /// Takes the row's dispatch ticket (#1788): true for the first copy of a held, queued row to reach a dispatch
  /// consumer; false for a row no longer held (its renewals ran out and it was released) or a duplicate copy of one
  /// already dispatching. A writer that does not track rows lets every copy through.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  bool TryBeginDispatch(Guid messageId) => true;

  /// <summary>Records that the row's completion was handed to the batched commit channel, so it stays held until the commit lands (#1788).</summary>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  void MarkCommitPending(Guid messageId) { }

  /// <summary>
  /// Records that the row's attempt failed and its failure was handed on to be stored, so it stays held until the failure
  /// lands (<see cref="ReleaseLandedFailure"/>) and no drain dispatches it again on that attempt (#3421). A row whose
  /// failure never lands is let go by <see cref="SweepLeases"/>, without a renewal: nobody is handling it. It is still
  /// leased then, so it can be offered again at once, on the same attempt.
  /// </summary>
  /// <param name="messageId">The row.</param>
  /// <returns>Whether the row is held; false for a row that is not, and from a writer that does not track rows.</returns>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InboxChannelWriterFailurePendingTests.cs</tests>
  bool HoldUntilFailureLands(Guid messageId) => false;

  /// <summary>
  /// Lets go of a row <see cref="HoldUntilFailureLands"/> held, once its failure was stored or is known never to be. A row
  /// held for any other reason, such as its next attempt, is left alone.
  /// </summary>
  /// <param name="messageId">The row.</param>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InboxChannelWriterFailurePendingTests.cs</tests>
  void ReleaseLandedFailure(Guid messageId) { }

  /// <summary>
  /// Marks the start of a fetch of leased rows (#3421). What the fetch returns is how the store stood while it ran, so a
  /// row this process finished with meanwhile comes back as if it were still to be done; <see cref="Examine"/> tells.
  /// </summary>
  /// <returns>The mark, to examine the fetched rows with and to end with <see cref="EndFetch"/>.</returns>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InboxChannelWriterOpenFetchTests.cs</tests>
  long BeginFetch() => 0;

  /// <summary>Ends a fetch, however it went: what it needed remembered is forgotten.</summary>
  /// <param name="mark">What <see cref="BeginFetch"/> returned.</param>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InboxChannelWriterOpenFetchTests.cs</tests>
  void EndFetch(long mark) { }

  /// <summary>
  /// What may be done with a row fetched under <paramref name="mark"/>. One passed over is not lost: it is leased or due in
  /// the store still, or done with, and a later claim offers what is left to do.
  /// </summary>
  /// <param name="messageId">The row.</param>
  /// <param name="mark">What <see cref="BeginFetch"/> returned before the fetch.</param>
  /// <returns>What may be done with it.</returns>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InboxChannelWriterOpenFetchTests.cs</tests>
  InboxFetchedRow Examine(Guid messageId, long mark) => IsInFlight(messageId) ? InboxFetchedRow.Held : InboxFetchedRow.New;

  /// <summary>Ends the row's dispatch: it stops being held unless its commit is pending (#1788).</summary>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  void EndDispatch(Guid messageId) { }

  /// <summary>
  /// Counts the held rows whose leases are due for renewal and removes those past their renewal cap (#1788).
  /// </summary>
  /// <param name="renewAfter">How long after its last renewal (or its arrival) a row's lease is renewed.</param>
  /// <param name="maxRenewals">Renewals a row may take in one state before it is no longer held.</param>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  InboxLeaseSweep SweepLeases(TimeSpan renewAfter, int maxRenewals) => InboxLeaseSweep.Empty;

  /// <summary>
  /// Payload bytes of the rows this process holds (#1793): queued, dispatching or waiting for their commit, measured as
  /// each payload's UTF-8 JSON. The drain admits no row that would take it past its working-set budget. Zero for a
  /// writer that does not track rows.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
  long HeldPayloadBytes => 0;

  /// <summary>
  /// Records that the drain turned rows away for the working-set byte budget (#1853): new inbox rows are not worth
  /// leasing until the rows held here total at most <paramref name="heldBytes"/>, the point at which the smallest row
  /// turned away fits again. Replaces any earlier mark; a mark already met sets nothing. Does nothing for a writer that
  /// does not track rows.
  /// </summary>
  /// <param name="heldBytes">The held total at or below which acquisition resumes; a negative value is read as zero.</param>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#working-set-budget</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InboxChannelWriterHeldRowsTests.cs:AcquisitionIsDeferred_WhileHeldIsAboveTheMark_AndResumesOnTheRemovalThatReachesItAsync</tests>
  void DeferInboxAcquisitionUntilHeldAtMost(long heldBytes) { }

  /// <summary>
  /// True while the drain has turned rows away for the working-set byte budget and the rows held here have not drained to
  /// where the smallest of them fits (#1853). The claim leases no new inbox rows meanwhile: each would be fetched, turned
  /// away and released again. Once a removal reaches the mark, <see cref="OnNewInboxWorkAvailable"/> is raised so the
  /// claim resumes at once. Always false for a writer that does not track rows.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#working-set-budget</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerAcquisitionBoundsTests.cs:WorkingSetFull_ClaimsLeaseNoNewInboxRows_UntilItDrainsAsync</tests>
  bool InboxAcquisitionDeferred => false;

  /// <summary>Distinct stream IDs for inbox rows currently held in flight (#3194).</summary>
  IEnumerable<Guid> InFlightStreams => [];

  /// <summary>Signals that no more work will be written.</summary>
  void Complete();

  /// <summary>Event raised when new inbox work is available.</summary>
  event Action? OnNewInboxWorkAvailable;

  /// <summary>Fires OnNewInboxWorkAvailable to wake the publisher worker.</summary>
  void SignalNewInboxWorkAvailable();
}
