// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

public class MessageFailureReasonTests {
  [Test]
  public async Task MessageFailureReason_HasExpectedValuesAsync() {
    // TUnitAssertions0005: Intentional enum value regression tests to ensure values don't accidentally change
#pragma warning disable TUnitAssertions0005
    await Assert.That((int)MessageFailureReason.None).IsEqualTo(0);
    await Assert.That((int)MessageFailureReason.TransportNotReady).IsEqualTo(1);
    await Assert.That((int)MessageFailureReason.TransportException).IsEqualTo(2);
    await Assert.That((int)MessageFailureReason.SerializationError).IsEqualTo(3);
    await Assert.That((int)MessageFailureReason.ValidationError).IsEqualTo(4);
    await Assert.That((int)MessageFailureReason.MaxAttemptsExceeded).IsEqualTo(5);
    await Assert.That((int)MessageFailureReason.LeaseExpired).IsEqualTo(6);
    await Assert.That((int)MessageFailureReason.EventStorageFailure).IsEqualTo(7);
    await Assert.That((int)MessageFailureReason.Throttled).IsEqualTo(8);
    await Assert.That((int)MessageFailureReason.SecurityContextEstablishmentFailure).IsEqualTo(10);
    await Assert.That((int)MessageFailureReason.EmptyStreamId).IsEqualTo(11);
    // Written by the store itself (migration 228), so the number is part of the SQL contract.
    await Assert.That((int)MessageFailureReason.MixedStreamRefused).IsEqualTo(22);
    // Written by wh_store_outbox_dead_letters (migration 256) through its caller, so the number is stored data.
    await Assert.That((int)MessageFailureReason.OutboxStoreFailed).IsEqualTo(23);
    // Written by wh_store_inbox_dead_letters (migration 257) through its caller, so the number is stored data.
    await Assert.That((int)MessageFailureReason.InboxStoreFailed).IsEqualTo(24);
    // Written by the store itself (migration 266), so the number is part of the SQL contract.
    await Assert.That((int)MessageFailureReason.StreamSealed).IsEqualTo(25);
    // Written by the store itself (migration 271), so the numbers are part of the SQL contract.
    await Assert.That((int)MessageFailureReason.StreamArchived).IsEqualTo(26);
    await Assert.That((int)MessageFailureReason.AwaitingRestore).IsEqualTo(27);
    // Written to wh_dead_letters by the inbox worker (#1996), so the numbers are stored data.
    await Assert.That((int)MessageFailureReason.ReceptorDenied).IsEqualTo(28);
    await Assert.That((int)MessageFailureReason.ReceptorQuarantined).IsEqualTo(29);
    // Written to wh_inbox_state by the inbox store pass (migration 551, #1630), so the number is part of the SQL contract.
    await Assert.That((int)MessageFailureReason.AwaitingStreamHead).IsEqualTo(30);
    // Written to wh_perspective_events.failure_reason by the perspective worker (#2591), so the number is stored data.
    await Assert.That((int)MessageFailureReason.EventBodyMissing).IsEqualTo(31);
    // Written to wh_inbox_state by the inbox store pass (migration 853, #1627), so the number is part of the SQL contract.
    await Assert.That((int)MessageFailureReason.AwaitingPredecessor).IsEqualTo(32);
    // Written to wh_inbox by process_inbox_failures for a handling that lost a stream version race (#2659).
    await Assert.That((int)MessageFailureReason.StreamVersionConflict).IsEqualTo(33);
    // Written to wh_dead_letters by the inbox worker for a receiver that requires a context the message lacks (#3079).
    await Assert.That((int)MessageFailureReason.SecurityContextRequired).IsEqualTo(35);
    // Written to wh_dead_letters by the inbox worker for a type this build has not registered, and read by the replay after
    // a deploy, wh_replay_held_dead_letters_for_generation (#3220), so the number is part of the SQL contract.
    await Assert.That((int)MessageFailureReason.SerializerRegistrationMissing).IsEqualTo(36);
    // Written to wh_dead_letters for a message of a later version, and read by wh_release_readable_dead_letters (#3375).
    await Assert.That((int)MessageFailureReason.WrittenByALaterVersion).IsEqualTo(37);
    await Assert.That((int)MessageFailureReason.Unknown).IsEqualTo(99);
#pragma warning restore TUnitAssertions0005
  }

  [Test]
  public async Task MessageFailureReason_CanConvertToIntAsync() {
    var reason = MessageFailureReason.TransportNotReady;
    int value = (int)reason;

    await Assert.That(value).IsEqualTo(1);
  }

  [Test]
  public async Task MessageFailureReason_CanConvertFromIntAsync() {
    int value = 2;
    var reason = (MessageFailureReason)value;

    await Assert.That(reason).IsEqualTo(MessageFailureReason.TransportException);
  }
}
