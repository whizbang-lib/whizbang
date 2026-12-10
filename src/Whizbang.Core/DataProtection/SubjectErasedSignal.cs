// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Signals;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The key store's erasure feed has new entries (#2980); the payload is the feed's head sequence, never a subject. Every
/// instance of the service that hears it reads the feed from the key store and drops the erased keys from its cache at
/// once, instead of at its next poll. Durable, so an instance that missed the notification hears it from the signal log;
/// the feed stays the source of truth, so a lost signal only delays the eviction to the next poll.
/// </summary>
/// <param name="Sequence">The feed's head sequence, as text.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureFollowerTests.cs</tests>
[WireName("subject-erased")]
public readonly record struct SubjectErasedSignal(string Sequence) : IPayloadSignal<SubjectErasedSignal> {
  /// <summary>A decision: recorded and replayed.</summary>
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.Durable;

  /// <summary>Every instance hears it.</summary>
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;

  /// <inheritdoc />
  public string Payload => Sequence;

  /// <inheritdoc />
  public static SubjectErasedSignal FromPayload(string payload) => new(payload);
}
