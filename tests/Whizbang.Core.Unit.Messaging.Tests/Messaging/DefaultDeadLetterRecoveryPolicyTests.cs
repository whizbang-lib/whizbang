// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// v0.502 — regression locks for <see cref="DefaultDeadLetterRecoveryPolicy"/>. The default
/// policy is the matrix operators inherit when they don't register a custom
/// <see cref="IDeadLetterRecoveryPolicy"/>. The shipped defaults in
/// <see cref="DeadLetterRecoveryOptions.PolicyByReason"/> drive the recovery worker's
/// per-reason retry cadence and the HoldForReview-after-exhaustion semantic; any silent
/// shift in this matrix would break operator expectations downstream.
/// </summary>
public class DefaultDeadLetterRecoveryPolicyTests {

  private static DefaultDeadLetterRecoveryPolicy _newPolicy(DeadLetterRecoveryOptions? opts = null) {
    return new DefaultDeadLetterRecoveryPolicy(Options.Create(opts ?? new DeadLetterRecoveryOptions()));
  }

  private static DeadLetterEntry _entry(
      MessageFailureReason reason,
      DeadLetterRecoveryStatus status = DeadLetterRecoveryStatus.Pending,
      Guid? streamId = null) {
    return new DeadLetterEntry(
      DeadLetterId: (Guid)TrackedGuid.New(),
      SourceTable: DeadLetterSourceTable.INBOX,
      SourceId: (Guid)TrackedGuid.New(),
      StreamId: streamId,
      MessageType: "Test.Event",
      FailureReason: reason,
      AttemptsWhenDlq: 10,
      DeadLetteredAt: DateTimeOffset.UtcNow,
      RecoveryStatus: status,
      RecoveryAttempts: 0,
      Generation: "whizbang/test-1");
  }

  [Test]
  public async Task Constructor_NullOptions_ThrowsArgumentNullExceptionAsync() {
    // ArgumentNullException.ThrowIfNull is unwrapped through Options.Create when the inner
    // value would be null; the policy itself checks options?.Value. Verify the contract.
    await Assert.That(() => new DefaultDeadLetterRecoveryPolicy(null!)).Throws<ArgumentNullException>();
  }

  // ===== GetPolicy =====

  [Test]
  public async Task GetPolicy_KnownReason_ReturnsConfiguredPolicyAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.Throttled));
    // Throttled default ships as AggressiveRetry / MaxRecoveryAttempts=3 / Cooldown=30 min.
    await Assert.That(result.Name).IsEqualTo("AggressiveRetry");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(3);
    await Assert.That(result.Cooldown).IsEqualTo(TimeSpan.FromMinutes(30));
    await Assert.That(result.HoldForReviewAfterExhaustion).IsFalse();
  }

  [Test]
  public async Task GetPolicy_TransportException_ReturnsMediumRetryAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.TransportException));
    await Assert.That(result.Name).IsEqualTo("MediumRetry");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(3);
    await Assert.That(result.Cooldown).IsEqualTo(TimeSpan.FromHours(1));
  }

  [Test]
  public async Task GetPolicy_MaxAttemptsExceeded_HoldsAfterExhaustionAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.MaxAttemptsExceeded));
    await Assert.That(result.Name).IsEqualTo("ConservativeRetry");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(1);
    await Assert.That(result.Cooldown).IsEqualTo(TimeSpan.FromHours(6));
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// A WHIZ133 refusal is the same event on the same stream every time it is re-driven, so recovery holds it for
  /// review instead of retrying it (#1546).
  /// </summary>
  [Test]
  public async Task GetPolicy_MixedStreamRefused_HoldsForReviewWithoutRetryAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.MixedStreamRefused));
    await Assert.That(result.Name).IsEqualTo("HoldForReview");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// A receiver that requires a security context refuses a stored envelope that carries none the same way on every
  /// re-drive, so recovery holds it for review and never retries it (#3079). It is no longer filed as
  /// MaxAttemptsExceeded, whose retry wrote a second dead letter for the same refusal.
  /// </summary>
  [Test]
  public async Task GetPolicy_SecurityContextRequired_HoldsForReviewWithoutRetryAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.SecurityContextRequired));
    await Assert.That(result.Name).IsEqualTo("HoldForReview");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// A message the build had no serializer registration for fails the same way on every retry of that build, so recovery
  /// holds it there (#3220); the replay after a deploy, not the rule, gives it its one attempt on a later build.
  /// </summary>
  [Test]
  public async Task GetPolicy_SerializerRegistrationMissing_HoldsOnTheBuildThatFailedAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.SerializerRegistrationMissing));
    await Assert.That(result.Name).IsEqualTo("HoldUntilDeploy");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>A message of a later version waits for the build that has it (#3375): no retry of this one reads it.</summary>
  [Test]
  public async Task GetPolicy_WrittenByALaterVersion_HoldsUntilABuildReadsItAsync() {
    var result = _newPolicy().GetPolicy(_entry(MessageFailureReason.WrittenByALaterVersion));

    await Assert.That(result.Name).IsEqualTo("HoldUntilRead");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  [Test]
  public async Task Options_ReplayMissingRegistrationsAfterDeploy_DefaultsOnAsync() {
    await Assert.That(new DeadLetterRecoveryOptions().ReplayMissingRegistrationsAfterDeploy).IsTrue()
      .Because("turn-key: a fixed build heals its registration-gap dead letters with no operator action");
  }

  /// <summary>
  /// A timeout establishing the context is transient, so it keeps the retry it had: it is not folded into the refusal.
  /// </summary>
  [Test]
  public async Task GetPolicy_SecurityContextEstablishmentFailure_IsNotHeldLikeARefusalAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.SecurityContextEstablishmentFailure));
    await Assert.That(result.MaxRecoveryAttempts).IsGreaterThan(0);
  }

  /// <summary>
  /// An event refused because its stream is sealed is refused the same way every time it is re-driven, so recovery
  /// holds it for review instead of retrying it (WS-3 S4).
  /// </summary>
  [Test]
  public async Task GetPolicy_StreamSealed_HoldsForReviewWithoutRetryAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.StreamSealed));
    await Assert.That(result.Name).IsEqualTo("HoldForReview");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// An archived stream whose type refuses appends refuses the same event every time it is re-driven, so recovery
  /// holds it for review instead of retrying it (WS-3 S9, #1738).
  /// </summary>
  [Test]
  public async Task GetPolicy_StreamArchived_HoldsForReviewWithoutRetryAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.StreamArchived));
    await Assert.That(result.Name).IsEqualTo("HoldForReview");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// A dead letter awaiting its stream's restore is held until the restore makes it due, so by the time recovery sees
  /// it the stream is back: it is redriven, a few times quickly, and held for review once that budget is spent (#1738).
  /// </summary>
  [Test]
  public async Task GetPolicy_AwaitingRestore_RedrivesSoonAfterTheRestore_ThenHoldsAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.AwaitingRestore));
    await Assert.That(result.Name).IsEqualTo("AfterRestore");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(3);
    await Assert.That(result.Cooldown).IsEqualTo(TimeSpan.FromMinutes(1));
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// A message a receptor interceptor denied is denied the same way on every re-drive, so it is held for an operator
  /// and never redriven on its own, whether it was dead-lettered or quarantined (#1996).
  /// </summary>
  [Test]
  [Arguments(MessageFailureReason.ReceptorDenied)]
  [Arguments(MessageFailureReason.ReceptorQuarantined)]
  public async Task GetPolicy_ReceptorDenial_HoldsForReviewWithoutRedriveAsync(MessageFailureReason reason) {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(reason));
    await Assert.That(result.Name).IsEqualTo("HoldForReview");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// A message the outbox batcher could not store is re-stored by recovery, soon and often, and held for review once
  /// that budget is spent (#1871).
  /// </summary>
  [Test]
  public async Task GetPolicy_OutboxStoreFailed_RetriesAggressivelyThenHoldsAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.OutboxStoreFailed));
    await Assert.That(result.Name).IsEqualTo("AggressiveRetry");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(5);
    await Assert.That(result.Cooldown).IsEqualTo(TimeSpan.FromMinutes(1));
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  /// <summary>
  /// A message the inbox batcher could not store is re-stored by recovery, soon and often, and held for review once
  /// that budget is spent (#1885).
  /// </summary>
  [Test]
  public async Task GetPolicy_InboxStoreFailed_RetriesAggressivelyThenHoldsAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.InboxStoreFailed));
    await Assert.That(result.Name).IsEqualTo("AggressiveRetry");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(5);
    await Assert.That(result.Cooldown).IsEqualTo(TimeSpan.FromMinutes(1));
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  [Test]
  public async Task GetPolicy_ValidationError_HoldsForReviewWithoutRetryAsync() {
    var policy = _newPolicy();
    var result = policy.GetPolicy(_entry(MessageFailureReason.ValidationError));
    await Assert.That(result.Name).IsEqualTo("HoldForReview");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(0);
    await Assert.That(result.HoldForReviewAfterExhaustion).IsTrue();
  }

  [Test]
  public async Task GetPolicy_UnknownReasonNotInDictionary_FallsBackToUnknownEntryAsync() {
    // The Unknown entry exists in defaults and serves as the fallback. Build options with
    // ONLY the Unknown entry to verify the fallback path explicitly.
    var opts = new DeadLetterRecoveryOptions {
      PolicyByReason = new Dictionary<MessageFailureReason, RecoveryPolicy> {
        [MessageFailureReason.Unknown] = new("FallbackTest", 99, TimeSpan.FromMinutes(7), HoldForReviewAfterExhaustion: true),
      },
    };
    var policy = _newPolicy(opts);
    // Pass a reason NOT in the dictionary; should hit the fallback path.
    var result = policy.GetPolicy(_entry(MessageFailureReason.Throttled));
    await Assert.That(result.Name).IsEqualTo("FallbackTest");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(99);
    await Assert.That(result.Cooldown).IsEqualTo(TimeSpan.FromMinutes(7));
  }

  // ===== GetStreamMode =====

  [Test]
  public async Task GetStreamMode_StreamIdPresent_ReturnsTailAwareAsync() {
    var policy = _newPolicy();
    var mode = policy.GetStreamMode(_entry(MessageFailureReason.Throttled, streamId: (Guid)TrackedGuid.New()));
    await Assert.That(mode).IsEqualTo(StreamRecoveryMode.TailAware);
  }

  [Test]
  public async Task GetStreamMode_StreamIdNull_ReturnsPerMessageAsync() {
    var policy = _newPolicy();
    var mode = policy.GetStreamMode(_entry(MessageFailureReason.Throttled, streamId: null));
    await Assert.That(mode).IsEqualTo(StreamRecoveryMode.PerMessage);
  }

  // ===== ShouldRecover =====

  [Test]
  public async Task ShouldRecover_PendingStatus_ReturnsTrueAsync() {
    var policy = _newPolicy();
    var should = policy.ShouldRecover(_entry(MessageFailureReason.Throttled, status: DeadLetterRecoveryStatus.Pending));
    await Assert.That(should).IsTrue();
  }

  [Test]
  public async Task ShouldRecover_RecoveringStatus_ReturnsTrueAsync() {
    // Recovering is a transient state — the worker may re-attempt these rows.
    var policy = _newPolicy();
    var should = policy.ShouldRecover(_entry(MessageFailureReason.Throttled, status: DeadLetterRecoveryStatus.Recovering));
    await Assert.That(should).IsTrue();
  }

  [Test]
  public async Task ShouldRecover_HoldForReview_ReturnsFalseAsync() {
    var policy = _newPolicy();
    var should = policy.ShouldRecover(_entry(MessageFailureReason.Throttled, status: DeadLetterRecoveryStatus.HoldForReview));
    await Assert.That(should).IsFalse();
  }

  [Test]
  public async Task ShouldRecover_Recovered_ReturnsFalseAsync() {
    var policy = _newPolicy();
    var should = policy.ShouldRecover(_entry(MessageFailureReason.Throttled, status: DeadLetterRecoveryStatus.Recovered));
    await Assert.That(should).IsFalse();
  }

  [Test]
  public async Task ShouldRecover_PermanentlyFailed_ReturnsFalseAsync() {
    var policy = _newPolicy();
    var should = policy.ShouldRecover(_entry(MessageFailureReason.Throttled, status: DeadLetterRecoveryStatus.PermanentlyFailed));
    await Assert.That(should).IsFalse();
  }

  [Test]
  public async Task GetPolicy_BrokerDeadLetter_ReturnsMediumRetryAsync() {
    var policy = _newPolicy();

    var result = policy.GetPolicy(_entry(MessageFailureReason.BrokerDeadLetter));

    await Assert.That(result.Name).IsEqualTo("MediumRetry")
      .Because("a broker dead-letter usually means 'this build could not process the message' — "
             + "worth retrying on a sane cadence (and generation replay re-offers it after each "
             + "deploy), not aggressively and not parked-on-arrival");
    await Assert.That(result.MaxRecoveryAttempts).IsEqualTo(3);
  }
}

