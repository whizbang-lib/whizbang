// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Data.Postgres.Tests.Shared;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3399: the messaging data plane on the Dapper driver, through its coordinator and dead-letter store exactly as the
/// claim loop and the drain, flush and lease-renewal workers call them: an outbox publish that succeeds, one that fails
/// and is retried, one that is dead-lettered at its attempt cap, an inbox message received and dispatched, a receptor
/// that fails, a lease renewed and then lost, and two instances claiming the same streams. The scenarios are shared
/// with the EF Core driver's parity test (<see cref="MessagingDataPlaneScenarios"/>), which asserts the two drivers
/// observe the same.
/// </summary>
/// <docs>data/drivers#the-messaging-data-plane-on-dapper</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ClaimWorkCall.cs</code-under-test>
[Category("Integration")]
public class DapperMessagingDataPlaneTests : PostgresTestBase {
  private MessagingDataPlaneScenarios.Plane _plane() => new(
    "plane-dapper",
    new DapperWorkCoordinator(ConnectionString, JsonContextRegistry.CreateCombinedOptions()),
    new DapperWorkCoordinator(ConnectionString, JsonContextRegistry.CreateCombinedOptions()),
    new DapperDeadLetterStore(ConnectionString),
    ConnectionString);

  [Test]
  public async Task AnOutboxMessage_IsClaimedFetchedPublishedAndCompletedAsync() =>
    await Assert.That(await MessagingDataPlaneScenarios.OutboxPublishSucceedsAsync(_plane())).IsNotEmpty();

  [Test]
  public async Task AFailedPublish_IsHeldForItsBackoff_ThenRetriedAndCompletedAsync() =>
    await Assert.That(await MessagingDataPlaneScenarios.OutboxPublishFailsThenRetriesAsync(_plane())).IsNotEmpty();

  [Test]
  public async Task AMessagePastItsAttemptCap_IsMovedToTheDeadLettersAsync() =>
    await Assert.That(await MessagingDataPlaneScenarios.OutboxIsDeadLetteredAtTheAttemptCapAsync(_plane())).IsNotEmpty();

  [Test]
  public async Task AnInboxMessage_IsClaimedFetchedAndCommittedAsync() =>
    await Assert.That(await MessagingDataPlaneScenarios.InboxIsReceivedAndDispatchedAsync(_plane())).IsNotEmpty();

  [Test]
  public async Task AFailedReceptor_IsHeldForItsBackoff_ThenRetriedAndCommittedAsync() =>
    await Assert.That(await MessagingDataPlaneScenarios.InboxReceptorFailsThenRetriesAsync(_plane())).IsNotEmpty();

  [Test]
  public async Task ALease_IsRenewedByItsHolder_AndLostToASuccessorOnceItLapsesAsync() =>
    await Assert.That(await MessagingDataPlaneScenarios.ALeaseIsRenewedThenLostAsync(_plane())).IsNotEmpty();

  [Test]
  public async Task TwoInstancesClaimingTheSameStreams_EachLeaseDisjointStreamsAsync() =>
    await Assert.That(await MessagingDataPlaneScenarios.TwoInstancesClaimTheSameStreamsAsync(_plane())).IsNotEmpty();
}
