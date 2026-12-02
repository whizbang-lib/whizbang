// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Signals;

namespace Whizbang.Core.Locks;

/// <summary>
/// Who holds a lock (#2714). Stored as <c>wh_lock_holdings.holder_kind</c>; the named-lock engine (#1390) adds acquire
/// for the other kinds.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs</tests>
public enum LockHolderKind {
  /// <summary>An operation (a multi-step command chain).</summary>
  Operation = 0,

  /// <summary>A saga.</summary>
  Saga = 1,

  /// <summary>A session, held while its holder stays alive.</summary>
  Session = 2,

  /// <summary>The operating mode: a capability that resolves to Hold. It has no lease.</summary>
  OperatingMode = 3,
}

/// <summary>How a key is held or waited for.</summary>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs</tests>
public enum LockMode {
  /// <summary>Shared: compatible with other shared holders.</summary>
  Shared = 0,

  /// <summary>Exclusive: the only holder.</summary>
  Exclusive = 1,
}

/// <summary>One holding and the key's waiters, as an operator sees it.</summary>
/// <param name="Token">The holding's token.</param>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">Its scope ('' for the whole service database).</param>
/// <param name="LockKey">The key.</param>
/// <param name="Mode">How it is held.</param>
/// <param name="HolderKind">Who holds it.</param>
/// <param name="HolderInstanceId">The instance that took it, when recorded.</param>
/// <param name="AcquiredAt">When.</param>
/// <param name="Waiters">How many wait on the key (parked messages included).</param>
/// <param name="OldestWaiterAt">When the oldest waiter began waiting; null when none waits.</param>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:Status_ListsEachHoldingWithItsWaiters_AndTheOldestAsync</tests>
public sealed record LockHolding(
    long Token, string LockName, string ScopeKey, string LockKey, LockMode Mode, LockHolderKind HolderKind, Guid? HolderInstanceId,
    DateTimeOffset AcquiredAt, long Waiters, DateTimeOffset? OldestWaiterAt);

/// <summary>The parked messages of the service: how many, and since when the oldest has waited.</summary>
/// <param name="Messages">How many messages are parked.</param>
/// <param name="OldestParkedAt">When the oldest was parked; null when none is.</param>
/// <param name="Streams">The streams that have a parked message.</param>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs</tests>
public sealed record ParkedMessages(long Messages, DateTimeOffset? OldestParkedAt, IReadOnlyList<Guid> Streams) {
  /// <summary>Nothing parked.</summary>
  public static ParkedMessages None { get; } = new(0, null, []);
}

/// <summary>A locked key as an operator sees it: its holdings, its queue, and who waits for whom (12).</summary>
/// <param name="Holdings">The key's holdings.</param>
/// <param name="Waiters">The key's queue, in request order.</param>
/// <param name="WaitsFor">Each waiting operation and the operations it waits for (a holder, or a waiter queued ahead).</param>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public sealed record LockExplanation(
    IReadOnlyList<LockHoldingInfo> Holdings, IReadOnlyList<LockWaiterInfo> Waiters, IReadOnlyList<(Guid Waiter, Guid WaitsFor)> WaitsFor);

/// <summary>
/// An operator's view and controls of the locks (#2714, grown by the named-lock engine #1390): every holding with its
/// waiters, the queues, an explanation of one key, and forced, audited releases and cancellations. Surfaced read-only on
/// the diagnostics endpoint; mutation only through this API.
/// </summary>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public interface ILockAdmin {
  /// <summary>Every holding, or those of one lock.</summary>
  /// <param name="lockName">The lock, or null for every lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The holdings, by token.</returns>
  Task<IReadOnlyList<LockHolding>> ListHoldingsAsync(string? lockName, CancellationToken cancellationToken);

  /// <summary>
  /// Releases the holding <paramref name="token"/> and hands its key to the waiters, recording who and why. A stale
  /// token is a no-op. The operating mode's holding of a capability that still resolves to Hold is refused (an
  /// <see cref="InvalidOperationException"/>): what it parked would be returned only to be held again; the way to release
  /// it is to change the operating mode.
  /// </summary>
  /// <param name="token">The holding.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="reason">Why; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was held and is now released.</returns>
  Task<bool> ForceReleaseAsync(long token, string actor, string reason, CancellationToken cancellationToken);

  /// <summary>The waiters <paramref name="filter"/> matches, in request order.</summary>
  /// <param name="filter">The filter.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The waiters.</returns>
  Task<IReadOnlyList<LockWaiterInfo>> ListWaitersAsync(LockFilter filter, CancellationToken cancellationToken);

  /// <summary>One key's holdings, queue and wait-for edges.</summary>
  /// <param name="lockName">The lock.</param>
  /// <param name="scopeKey">The scope.</param>
  /// <param name="key">The key.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The explanation.</returns>
  Task<LockExplanation> ExplainAsync(string lockName, string scopeKey, string key, CancellationToken cancellationToken);

  /// <summary>Releases every holding of an operation (audited, each holder told through <see cref="LockLost"/>).</summary>
  /// <param name="operationId">The operation.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="reason">Why; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many holdings were released.</returns>
  Task<int> ForceReleaseOperationAsync(Guid operationId, string actor, string reason, CancellationToken cancellationToken);

  /// <summary>Cancels an operation's pending waits; each parked command among them is refused with reason canceled.</summary>
  /// <param name="operationId">The operation.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="reason">Why; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many waits were canceled.</returns>
  Task<int> CancelWaitAsync(Guid operationId, string actor, string reason, CancellationToken cancellationToken);
}

/// <summary>
/// The lock tables as the operating mode uses them (#2714): a holding without a lease, its release with hand-off, a
/// claimed inbox message parked on a key in place of its completion, and the re-dispatch of granted parked messages.
/// The Postgres drivers register it.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs</tests>
public interface ILockStore {
  /// <summary>Every holding, or those of one lock, with each key's waiters.</summary>
  /// <param name="lockName">The lock, or null for every lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The holdings, by token.</returns>
  Task<IReadOnlyList<LockHolding>> ListHoldingsAsync(string? lockName, CancellationToken cancellationToken);

  /// <summary>Releases a holding as an operator, recording who and why; a stale token is a no-op.</summary>
  /// <param name="token">The holding.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="reason">Why; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was held and is now released.</returns>
  Task<bool> ForceReleaseAsync(long token, string actor, string reason, CancellationToken cancellationToken);

  /// <summary>An exclusive holding without a lease on the key, or the key's exclusive holding when it has one.</summary>
  /// <param name="lockName">The lock.</param>
  /// <param name="scopeKey">The scope.</param>
  /// <param name="lockKey">The key.</param>
  /// <param name="holderKind">Who holds it.</param>
  /// <param name="instanceId">The instance taking it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The holding's token.</returns>
  Task<long> AcquireHoldAsync(string lockName, string scopeKey, string lockKey, LockHolderKind holderKind, Guid instanceId,
    CancellationToken cancellationToken);

  /// <summary>Releases a holding (audited) and hands its key to the waiters; a stale token is a no-op.</summary>
  /// <param name="token">The holding.</param>
  /// <param name="reason">Why.</param>
  /// <param name="actor">Who.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was held.</returns>
  Task<bool> ReleaseAsync(long token, string reason, string actor, CancellationToken cancellationToken);

  /// <summary>
  /// Parks a claimed inbox message on a key, as a shared waiter that keeps its inbox row, in place of its completion: no
  /// attempt is spent and nothing is dead-lettered. With no key, it parks behind its stream's last parked message.
  /// </summary>
  /// <param name="messageId">The inbox message.</param>
  /// <param name="lockName">The lock; null with <paramref name="lockKey"/> to park behind the stream.</param>
  /// <param name="lockKey">The key; null to park behind the stream.</param>
  /// <param name="holdAs">
  /// When set, the key is held by this holder kind, in the same transaction, if nobody holds it exclusively, so the message
  /// waits rather than being granted at once (a park under the operating mode's Hold always lands on a held key, even
  /// after its holding was released behind its back); null parks on the key as it is.
  /// </param>
  /// <param name="instanceId">The instance parking it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was parked (false when the row is gone, or a follower's stream has nothing parked).</returns>
  Task<bool> ParkInboxMessageAsync(
      Guid messageId, string? lockName, string? lockKey, LockHolderKind? holdAs, Guid instanceId, CancellationToken cancellationToken);

  /// <summary>
  /// Returns granted parked messages to the inbox as they were, each stream's run in request order, up to
  /// <paramref name="maxRuns"/> runs; one re-dispatcher takes each run.
  /// </summary>
  /// <param name="maxRuns">The most runs this call takes.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The messages returned.</returns>
  Task<IReadOnlyList<Guid>> RedispatchParkedAsync(int maxRuns, CancellationToken cancellationToken);

  /// <summary>The parked messages: their count, the oldest, and their streams.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The summary.</returns>
  Task<ParkedMessages> ParkedAsync(CancellationToken cancellationToken);
}

/// <summary>A holding was released and its key handed to its waiters (#2714); the payload is the token.</summary>
/// <param name="Token">The released token, as text.</param>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/OperatingModeLocksTests.cs</tests>
[WireName("lock-released")]
public readonly record struct LockReleasedSignal(string Token) : IPayloadSignal<LockReleasedSignal> {
  /// <summary>A decision: recorded and replayed, so an instance that missed it re-dispatches anyway.</summary>
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.Durable;

  /// <summary>Every instance hears it.</summary>
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;

  /// <inheritdoc />
  public string Payload => Token;

  /// <inheritdoc />
  public static LockReleasedSignal FromPayload(string payload) => new(payload);
}

/// <summary>A message was parked (#2714); the payload is its stream ('' when it has none).</summary>
/// <param name="StreamId">The stream, as text.</param>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/OperatingModeLocksTests.cs</tests>
[WireName("lock-waiter-parked")]
public readonly record struct LockWaiterParkedSignal(string StreamId) : IPayloadSignal<LockWaiterParkedSignal> {
  /// <summary>A decision: recorded and replayed.</summary>
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.Durable;

  /// <summary>Every instance hears it.</summary>
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;

  /// <inheritdoc />
  public string Payload => StreamId;

  /// <inheritdoc />
  public static LockWaiterParkedSignal FromPayload(string payload) => new(payload);
}
