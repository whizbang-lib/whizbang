// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Offloads;

/// <summary>
/// Configuration for the send-side body-offload (claim-check) strategy.
/// Determines when a message body is uploaded to a body-store and replaced
/// on the wire with a <see cref="MessageBodyClaim"/>.
/// </summary>
/// <docs>fundamentals/offloads/message-body-store</docs>
public sealed class MessageBodyOffloadOptions {
  /// <summary>
  /// Provider name to use for offload. MUST match a registered
  /// <see cref="IMessageBodyStore"/> (via
  /// <see cref="OffloadServiceCollectionExtensions.AddWhizbangMessageBodyStore{TStore}"/>).
  /// <c>null</c> disables offload entirely — large messages publish inline
  /// regardless of transport size limits (and may hit transport ceilings).
  /// </summary>
  public string? ProviderName { get; set; }

  /// <summary>
  /// The registered <see cref="IMessageBodyCipher"/> that seals every offloaded body before it is
  /// uploaded (issue #704). Null (the default) stores bodies as serialized. When set, the upload
  /// call receives sealed bytes, the claim carries the cipher descriptor, and the receiver must
  /// have the same cipher name registered (<c>AddWhizbangMessageBodyCipher</c> or
  /// <c>AddWhizbangAesGcmBodyCipher</c>) or it dead-letters the claim as cipher-unknown.
  /// </summary>
  public string? CipherName { get; set; }

  /// <summary>
  /// When <see langword="true"/>, a receiver refuses any body claim that carries no cipher descriptor
  /// and dead-letters it as <see cref="Messaging.MessageFailureReason.BodyClaimUnsealed"/> without
  /// fetching the body. Off by default so sealing can be turned on one sender at a time; turn it on
  /// for a receiver once every sender it hears from sets <see cref="CipherName"/>. Without it, anyone
  /// able to write the store and send a claim can hand the receiver a body in the clear.
  /// </summary>
  public bool RequireSealedBodies { get; set; }

  /// <summary>
  /// Body size in bytes at or above which offload kicks in. Set BELOW the
  /// transport's <c>MaxMessageSizeBytes</c> to leave headroom for envelope
  /// metadata (typical: 64 KB for Azure Service Bus Standard's 256 KB
  /// ceiling — 25% of the wire limit).
  /// </summary>
  public long SizeThresholdBytes { get; set; } = 64L * 1024L;

  /// <summary>
  /// When <c>true</c>, the transport consumer deletes the body via
  /// <see cref="IMessageBodyStore.DeleteAsync"/> in the background as soon as
  /// the inbox insert commits, before the message is processed. Use it only
  /// when a message has one subscriber: the first subscriber to store the
  /// message deletes the body, and another that has not downloaded it yet can
  /// no longer read it. When <c>false</c> (default), the passive sweep
  /// (<see cref="PassiveExpiry"/>) deletes the body, which is safe with any
  /// number of subscribers.
  /// </summary>
  public bool ActiveCleanup { get; set; }

  /// <summary>
  /// Age past which the passive sweep deletes an offloaded blob and removes its ledger row.
  /// Default 30 days; <c>null</c> turns the sweep off entirely (the provider-side lifecycle rule
  /// is then the ONLY cleanup — verify it exists). Evaluated against the ledger's
  /// <c>uploaded_at</c> (DB clock) AT SWEEP TIME, so changing this value is retroactive over every
  /// existing blob; nothing is stamped per blob.
  /// <para>
  /// FLOOR: must exceed the transport's DLQ retention plus expected recovery latency — a
  /// dead-lettered claim envelope re-driven through DLQ recovery must still rehydrate, or the
  /// replay dies with <see cref="BodyClaimDownloadException"/>.
  /// </para>
  /// </summary>
  public TimeSpan? PassiveExpiry { get; set; } = TimeSpan.FromDays(30);

  /// <summary>
  /// Minimum interval between passive sweeps service-wide. Replicas race on the settings CAS
  /// watermark and exactly one wins per window, so N replicas never issue N delete storms against
  /// the same container. Default 1 hour.
  /// </summary>
  public TimeSpan PassiveSweepClaimWindow { get; set; } = TimeSpan.FromHours(1);

  /// <summary>Ledger rows fetched per sweep batch. Default 500.</summary>
  public int PassiveSweepBatchSize { get; set; } = 500;

  /// <summary>
  /// Upper bound on batches per maintenance cycle, so an adoption-sized backlog drains across
  /// cycles instead of monopolizing one. Default 10.
  /// </summary>
  public int PassiveSweepMaxBatchesPerCycle { get; set; } = 10;

  /// <summary>
  /// Bounded timeout for a single body-store download during receive-side rehydration. A download
  /// that exceeds this is aborted and surfaced as a retryable failure (the transport redelivers the
  /// message) instead of stalling the consumer indefinitely on a hung blob call. Default: 100s.
  /// </summary>
  public TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromSeconds(100);

  /// <summary>
  /// The fraction of a key encryption key's wrap limit (2^32 for the built-in local keys) one process may use before the
  /// <c>offload-key-budget</c> health component reads degraded, the signal to rotate the key. Each process counts only its
  /// own wraps since it started, so the default, 1/64, warns a fleet of up to 32 replicas sealing evenly before the fleet
  /// has used half the limit. Lower it for a larger fleet. See <see cref="MessageBodyKeyWrapBudget"/>.
  /// </summary>
  /// <docs>fundamentals/security/cryptography#wrap-budget</docs>
  public double KeyWrapBudgetWarningFraction { get; set; } = 1.0 / 64;
}
