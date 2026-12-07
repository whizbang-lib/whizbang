// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2905: a type lane (the ledger row per origin, tenant and type) that a checkpoint gap opened and its repair answered is
/// re-checked over the type's whole history, so the answer's success closes it. The checkpoint path opens the row with a
/// grant and a pending answer and reports no deficit; the answer stamps it answered and nothing more. The per-stream
/// re-check skips type lanes, the drain's type-lane branch needs a reported deficit, and the type-lane re-check took only
/// rows repair gave up on, so the healed row stayed open for good and its spent attempts passed to the next gap.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/997_AnAnsweredTypeLaneIsRechecked.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-answered-type-lane-is-rechecked-over-the-whole-history</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityAnsweredTypeLaneRecheckSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.OrderPlaced, Upstream.Contracts";
  private const int MAX_ATTEMPTS = 8;

  // Fixed instants, not the host clock: every function under test takes the caller's clock.
  private static readonly DateTimeOffset _t0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _backoff = TimeSpan.FromSeconds(300);
  private static readonly TimeSpan _answerTimeout = TimeSpan.FromMinutes(180);
  private static readonly TimeSpan _interval = TimeSpan.FromMinutes(120);
  private static readonly IntegrityGivenUpRearm _neverRearm = new(MAX_ATTEMPTS, TimeSpan.FromDays(3650), TimeSpan.FromDays(3650));
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task ClaimTypeLaneRecheck_ATypeLaneACheckpointGapRepaired_IsClaimedOnceItsAnswerLandsAsync() {
    var coordinator = _coordinator();
    var lane = await _laneAsync();
    await _openGapAsync(coordinator, lane, _t0);
    await _answerAsync(coordinator, lane, _t0.AddMinutes(5));

    var claimed = await _claimAsync(coordinator, lane, _t0.AddMinutes(10));

    await Assert.That(claimed).IsEquivalentTo([lane])
      .Because("the answer may have closed the gap, and only a whole-history comparison can say so for a type lane");
  }

  [Test]
  public async Task ClaimTypeLaneRecheck_AnAnsweredTypeLane_IsReCheckedOncePerInterval_AndANewerAnswerAtOnceAsync() {
    var coordinator = _coordinator();
    var lane = await _laneAsync();
    await _openGapAsync(coordinator, lane, _t0);
    await _answerAsync(coordinator, lane, _t0.AddMinutes(5));
    var first = _t0.AddMinutes(10);
    _ = await _claimAsync(coordinator, lane, first);

    var withinTheInterval = await _claimAsync(coordinator, lane, first + _interval - TimeSpan.FromSeconds(1));
    var pastTheInterval = await _claimAsync(coordinator, lane, first + _interval + TimeSpan.FromSeconds(1));
    var afterThat = first + _interval + TimeSpan.FromSeconds(1);
    // The type is asked for again (a new gap, or the drain's re-ask), and that ask's answer lands.
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(lane.OriginServiceId, [lane], 101, 501, afterThat.AddMinutes(1), _answerTimeout);
    await _answerAsync(coordinator, lane, afterThat.AddMinutes(5));
    var newerAnswer = await _claimAsync(coordinator, lane, afterThat.AddMinutes(10));

    await Assert.That(withinTheInterval).IsEmpty()
      .Because("its comparison was asked for; a lost answer is asked for again on the interval, not on every tick");
    await Assert.That(pastTheInterval).IsEquivalentTo([lane]).Because("an answer that never came is asked for again");
    await Assert.That(newerAnswer).IsEquivalentTo([lane])
      .Because("an answer that landed since the last comparison is compared at once");
  }

  [Test]
  public async Task ClaimTypeLaneRecheck_ATypeLaneAwaitingAnAnswer_OrNeverAnswered_IsLeftAloneAsync() {
    var coordinator = _coordinator();
    var reAsked = await _laneAsync();
    var neverAnswered = await _laneAsync();
    await _openGapAsync(coordinator, reAsked, _t0);
    await _answerAsync(coordinator, reAsked, _t0.AddMinutes(5));
    // Asked again after its answer (the drain's re-ask): the new answer is on its way.
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(reAsked.OriginServiceId, [reAsked], 101, 501, _t0.AddMinutes(20), _answerTimeout);
    await _openGapAsync(coordinator, neverAnswered, _t0);

    var reAskedClaim = await _claimAsync(coordinator, reAsked, _t0.AddMinutes(30));
    var neverAnsweredClaim = await _claimAsync(coordinator, neverAnswered, _t0.AddMinutes(30));

    await Assert.That(reAskedClaim).IsEmpty().Because("the answer to the latest ask is still on its way");
    await Assert.That(neverAnsweredClaim).IsEmpty().Because("nothing has answered it, so there is nothing to compare yet");
  }

  [Test]
  public async Task ClaimTypeLaneRecheck_APerStreamRowAnswered_IsNotATypeLaneAsync() {
    var coordinator = _coordinator();
    var lane = await _laneAsync();
    var stream = lane with { StreamId = TrackedGuid.New().Value };
    await _openGapAsync(coordinator, stream, _t0);
    await _answerAsync(coordinator, stream, _t0.AddMinutes(5));

    var claimed = await _claimAsync(coordinator, lane, _t0.AddMinutes(10));

    await Assert.That(claimed).IsEmpty().Because("a per-stream row is the per-stream re-check's");
  }

  // ===== helpers =====

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  /// <summary>The type lane of a new origin for the stored form of the test's type.</summary>
  private async Task<IntegrityRepairLedger.DivergenceKey> _laneAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT normalize_event_type($1)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = MESSAGE_TYPE });
    return new IntegrityRepairLedger.DivergenceKey(TrackedGuid.New().Value, null, (string)(await cmd.ExecuteScalarAsync())!, Guid.Empty);
  }

  /// <summary>
  /// A confirmed checkpoint gap, as IntegrityCheckpointReceptor asks for it: a grant on the type lane (no deficit is
  /// reported) and the pending answer stamped with the gap's window.
  /// </summary>
  private static async Task _openGapAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, DateTimeOffset at) {
    if (!await coordinator.IntegrityTryBeginRepairAsync(key, at, _backoff, MAX_ATTEMPTS)) {
      throw new InvalidOperationException("precondition: the checkpoint gap's repair is granted");
    }
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(key.OriginServiceId, [key], 101, 501, at, _answerTimeout);
  }

  /// <summary>
  /// The repair's answer: a redelivered event of the type is stored in the inbox, and the bundle that carried it is
  /// recorded, which answers the bucket and its type lane.
  /// </summary>
  private async Task _answerAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, DateTimeOffset at) {
    var eventId = TrackedGuid.New().Value;
    var streamId = key.StreamId == Guid.Empty ? TrackedGuid.New().Value : key.StreamId;
    await _coordinator().StoreInboxMessagesAsync([_message(eventId, streamId, key.OriginServiceId, 200)], partitionCount: 100);
    _ = await coordinator.IntegrityRecordBundleAnswerAsync(key.OriginServiceId, [eventId], [200], at)
      ?? throw new InvalidOperationException("the bundle answer was not recorded");
  }

  private static Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>> _claimAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey lane, DateTimeOffset now) =>
    ((IWorkCoordinator)coordinator).IntegrityClaimTypeLaneRecheckAsync([lane.OriginServiceId], now - _interval, _neverRearm, now, 10);

  private static InboxMessage _message(Guid messageId, Guid streamId, Guid origin, long sequence) => new() {
    MessageId = messageId,
    HandlerName = "OrderPlacedHandler",
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("""{"reference":"R-1"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    EnvelopeType = EnvelopeTypeNameHelper.Format(MESSAGE_TYPE),
    StreamId = streamId,
    IsEvent = true,
    Flags = EventFlags.None,
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    MessageType = MESSAGE_TYPE,
    SourceServiceId = origin,
    SourceCommitSequence = sequence,
    Priority = 250,
    RestoreIfMissing = true,
  };
}
