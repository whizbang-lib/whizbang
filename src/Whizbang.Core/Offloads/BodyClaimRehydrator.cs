// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Offloads;

/// <summary>
/// Receive-side rehydrate for body-offload claim envelopes. The transport
/// deserializes a wire message with the <c>whizbang.is-claim</c> header
/// as <see cref="MessageEnvelope{T}"/> of <see cref="BodyClaimEnvelopePayload"/>;
/// this rehydrator downloads the original body bytes via the registered
/// <see cref="IMessageBodyStore"/>, verifies the SHA-256 hash, deserializes
/// the bytes as the original envelope type, and returns the rehydrated
/// envelope so downstream code (inbox serialization, receptors, perspectives)
/// processes the original message as if the claim wasn't there.
/// </summary>
/// <docs>fundamentals/offloads/message-body-store</docs>
public static class BodyClaimRehydrator {

  /// <summary>
  /// Inspects <paramref name="envelope"/>. When its payload is a
  /// <see cref="BodyClaimEnvelopePayload"/>, downloads + hash-verifies the
  /// original body and returns the rehydrated envelope. Otherwise returns a
  /// pass-through (the original envelope unchanged). On dead-letter
  /// conditions (provider unknown / hash mismatch) returns a failure result
  /// the caller routes to DLQ.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyClaimRehydratorCrossContextTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One decision over the claim's states; each branch is a documented outcome the caller routes on.")]
  public static async Task<RehydrateResult> MaybeRehydrateAsync(
      IMessageEnvelope envelope,
      string? envelopeTypeHeader,
      JsonSerializerOptions jsonOptions,
      IServiceProvider serviceProvider,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(envelope);
    ArgumentNullException.ThrowIfNull(jsonOptions);
    ArgumentNullException.ThrowIfNull(serviceProvider);

    if (envelope.Payload is not BodyClaimEnvelopePayload claimPayload) {
      // Not a claim — pass through unchanged.
      return RehydrateResult.PassThrough(envelope, envelopeTypeHeader);
    }

    var claim = claimPayload.Claim;

    var store = serviceProvider.GetKeyedService<IMessageBodyStore>(claim.ProviderName);
    if (store is null) {
      return RehydrateResult.DeadLetter(
        MessageFailureReason.BodyClaimProviderUnknown,
        $"Receiver does not have an IMessageBodyStore registered under provider name '{claim.ProviderName}'. Register the matching AddWhizbang*Offload(name) (e.g., AddWhizbangInMemoryOffload, AddWhizbangAzureBlobOffload) on the receiver service.");
    }

    var offloadOptions = serviceProvider.GetOptionsValue<MessageBodyOffloadOptions>();
    if (claim.Cipher is null && offloadOptions?.RequireSealedBodies == true) {
      return RehydrateResult.DeadLetter(
        MessageFailureReason.BodyClaimUnsealed,
        $"Body claim for storage key '{claim.StorageKey}' on provider '{claim.ProviderName}' is not sealed, and this receiver requires sealed bodies (MessageBodyOffloadOptions.RequireSealedBodies). Configure a cipher on the sender.");
    }

    var downloadTimeout = offloadOptions?.DownloadTimeout ?? TimeSpan.FromSeconds(100);
    ReadOnlyMemory<byte> downloaded;
    MessageBodyCipherDescriptor? storedCipher;
    using (var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)) {
      downloadCts.CancelAfter(downloadTimeout);
      try {
        var download = await store.DownloadWithDescriptorAsync(claim, options: null, downloadCts.Token);
        downloaded = download.Body;
        storedCipher = download.StoredCipher;
      } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
        throw;  // genuine host shutdown — propagate untouched so the consumer stops cleanly.
      } catch (CryptographicException ex) {
        // The descriptor kept beside the body (#2792) is unreadable: altered or corrupted, which a retry cannot fix.
        return RehydrateResult.DeadLetter(
          MessageFailureReason.BodyClaimIntegrityFailure,
          $"The cipher descriptor stored beside the body could not be read: {ex.Message} Provider '{claim.ProviderName}' storage key '{claim.StorageKey}'.");
      } catch (Exception ex) {
        // Transient store/network failure OR a bounded download timeout. Throw (do NOT dead-letter):
        // the body is very likely present on a later attempt, so the transport redelivers the message
        // for a bounded, automatic retry, and only after the transport's max-delivery count does it
        // DLQ. Integrity / deserialization / unknown-provider failures below stay terminal dead-letters.
        var reason = downloadCts.IsCancellationRequested
          ? $"exceeded the {downloadTimeout.TotalSeconds:0}s download timeout"
          : $"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}";
        throw new BodyClaimDownloadException(
          $"Body store '{claim.ProviderName}' download failed for claim '{claim.StorageKey}' ({reason}) — will retry via redelivery.", ex);
      }
    }

    var actualHash = "sha256-" + Convert.ToHexString(SHA256.HashData(downloaded.Span));
    if (!string.Equals(actualHash, claim.ContentHash, StringComparison.Ordinal)) {
      return RehydrateResult.DeadLetter(
        MessageFailureReason.BodyClaimIntegrityFailure,
        $"Body integrity check failed: claim expected {claim.ContentHash}, downloaded body hashes to {actualHash}. Provider '{claim.ProviderName}' storage key '{claim.StorageKey}'.");
    }

    // Sealed body (issue #704): the hash above verified the STORED bytes, so nothing unverified
    // reaches the cipher; the authenticated cipher now covers the plaintext.
    if (claim.Cipher is { } descriptor) {
      // A re-wrap (#2792) moves the stored copy to a newer key, so it is preferred, but only when it describes this very
      // body: the content hash does not cover it, so only the key id and the wrapped key may differ from the claim's.
      if (storedCipher is { } stored) {
        if (!_describesTheSameBody(descriptor, stored)) {
          return RehydrateResult.DeadLetter(
            MessageFailureReason.BodyClaimIntegrityFailure,
            $"The cipher descriptor stored beside the body does not describe the body the claim names (cipher, algorithms, format or nonce differ); it was altered. Provider '{claim.ProviderName}' storage key '{claim.StorageKey}'.");
        }
        descriptor = stored;
      }
      var cipher = serviceProvider.GetKeyedService<IMessageBodyCipher>(descriptor.CipherName);
      if (cipher is null) {
        return RehydrateResult.DeadLetter(
          MessageFailureReason.BodyClaimCipherUnknown,
          $"Receiver does not have an IMessageBodyCipher registered under cipher name '{descriptor.CipherName}' (key '{descriptor.KeyId}'). Register the matching AddWhizbangMessageBodyCipher / AddWhizbangAesGcmBodyCipher on the receiver service.");
      }
      try {
        downloaded = await cipher.OpenAsync(downloaded, descriptor, cancellationToken);
      } catch (CryptographicException ex) {
        return RehydrateResult.DeadLetter(
          MessageFailureReason.BodyClaimIntegrityFailure,
          $"Body could not be opened with cipher '{descriptor.CipherName}' under key '{descriptor.KeyId}': {ex.Message}. The stored bytes matched the claim hash, so the key or the descriptor is wrong, not the storage. Provider '{claim.ProviderName}' storage key '{claim.StorageKey}'.");
      }
    }

    // The complete chain, not the host's options as given: the transport reads the same body inline with
    // every registered context, so an offloaded body must resolve against them too. A host that registered
    // its generated facade's four fixed contexts could otherwise not name a polymorphic member whose derived
    // type lives in a contracts assembly's context, and the offloaded message dead-lettered while its
    // inline twins were delivered (#939).
    var typeInfo = Whizbang.Core.Serialization.JsonContextRegistry.GetTypeInfoByName(
      claimPayload.OriginalTypeName, Whizbang.Core.Serialization.JsonContextRegistry.WithCompleteChain(jsonOptions));
    if (typeInfo is null) {
      return RehydrateResult.DeadLetter(
        MessageFailureReason.SerializationError,
        $"No JsonTypeInfo registered for the original envelope type '{claimPayload.OriginalTypeName}'. Receiver cannot rehydrate the body — register the type in a JsonSerializerContext.");
    }

    IMessageEnvelope? rehydrated;
    try {
      rehydrated = JsonSerializer.Deserialize(downloaded.Span, typeInfo) as IMessageEnvelope;
    } catch (Exception ex) when (ex is JsonException or NotSupportedException) {
      // NotSupportedException is how System.Text.Json reports metadata it cannot find (a polymorphic
      // member whose discriminator this service cannot resolve, a type no context holds). It is as
      // terminal on this build as malformed JSON, so it dead-letters rather than escaping to the
      // transport, where it would be redelivered until the broker gave up on it (#915). The verified
      // bytes travel with the result so the dead letter holds the original body, not just the claim.
      return RehydrateResult.DeadLetter(
        MessageFailureReason.SerializationError,
        $"Failed to deserialize rehydrated body as '{claimPayload.OriginalTypeName}': {ex.Message}",
        rawBody: System.Text.Encoding.UTF8.GetString(downloaded.Span));
    }

    if (rehydrated is null) {
      return RehydrateResult.DeadLetter(
        MessageFailureReason.SerializationError,
        "Deserialized rehydrated body but result is null or wrong shape; expected IMessageEnvelope.",
        rawBody: System.Text.Encoding.UTF8.GetString(downloaded.Span));
    }
    MessageParseDiagnostics.Record(rehydrated.MessageId.Value, MessageParseSource.OffloadRehydration, MessageParseKind.Envelope);

    // Observe the rehydration (bounded dimensions: message type + namespace — never message IDs).
    var metrics = serviceProvider.GetService<TransportMetrics>();
    if (metrics is not null) {
      var typeTag = new KeyValuePair<string, object?>("message.type", TypeNameFormatter.GetPayloadFullName(claimPayload.OriginalTypeName));
      var nsTag = new KeyValuePair<string, object?>("message.namespace", TypeNameFormatter.GetPayloadNamespace(claimPayload.OriginalTypeName));
      metrics.BodyClaimRehydratedCount.Add(1, typeTag, nsTag);
      metrics.BodyClaimRehydratedBytes.Record(downloaded.Length, typeTag, nsTag);
    }

    // Active-cleanup option: when MessageBodyOffloadOptions.ActiveCleanup is true,
    // surface the claim so the receive-side worker can delete the body after the
    // inbox row commits. When false (default), receivers rely on the provider's
    // storage-level TTL / lifecycle rule — simpler, safer in fan-out topologies.
    var options = serviceProvider.GetService<IOptionsMonitor<MessageBodyOffloadOptions>>()?.CurrentValue;
    var cleanupClaim = options?.ActiveCleanup == true ? claim : null;

    return RehydrateResult.Rehydrated(rehydrated, claimPayload.OriginalTypeName, cleanupClaim) with {
      ReceivedPayload = Whizbang.Core.Transports.ReceivedEnvelopeReader.PayloadOf(downloaded.Span, typeInfo.Options),
    };
  }

  // Everything but the key id and the wrapped key, which a re-wrap changes, must match the claim's copy.
  private static bool _describesTheSameBody(MessageBodyCipherDescriptor claimed, MessageBodyCipherDescriptor stored) =>
    string.Equals(claimed.CipherName, stored.CipherName, StringComparison.Ordinal)
    && string.Equals(claimed.Algorithm, stored.Algorithm, StringComparison.Ordinal)
    && string.Equals(claimed.WrapAlgorithm, stored.WrapAlgorithm, StringComparison.Ordinal)
    && claimed.FormatVersion == stored.FormatVersion
    && claimed.Nonce.Span.SequenceEqual(stored.Nonce.Span);
}

/// <summary>
/// Outcome of <see cref="BodyClaimRehydrator.MaybeRehydrateAsync"/>.
/// Either the envelope was not a claim (pass-through), the claim was
/// successfully rehydrated, or the message must be dead-lettered.
/// </summary>
public sealed record RehydrateResult {
  /// <summary>The envelope to continue processing (original or rehydrated). Null when <see cref="IsDeadLetter"/> is true.</summary>
  public IMessageEnvelope? Envelope { get; init; }

  /// <summary>The envelope type name to use downstream (header value for pass-through; <c>OriginalTypeName</c> for rehydrated).</summary>
  public string? EnvelopeType { get; init; }

  /// <summary>True if processing must stop and the message be dead-lettered.</summary>
  public bool IsDeadLetter { get; init; }

  /// <summary>Failure reason when <see cref="IsDeadLetter"/> is true.</summary>
  public MessageFailureReason FailureReason { get; init; }

  /// <summary>Human-readable failure description for logs / dashboards.</summary>
  public string? FailureDescription { get; init; }

  /// <summary>
  /// On a dead-letter result, the downloaded, integrity-verified (and opened) original body when the
  /// failure came after download — what a dead-letter record must hold for the message to be replayed.
  /// Null when the body was never obtained (unknown provider, hash mismatch, unopenable cipher).
  /// </summary>
  /// <docs>fundamentals/offloads/message-body-store</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:OffloadedBodyUnreadable_DeadLetteredWithDownloadedBodyAsync</tests>
  public string? RawBody { get; init; }

  /// <summary>
  /// On a rehydrated result, the original body's payload exactly as its sender wrote it, which is what the consumer
  /// stores (#3389); null otherwise.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:OffloadedMessage_WithAFieldThisBuildDoesNotHave_IsStoredAsSentAsync</tests>
  public JsonElement? ReceivedPayload { get; init; }

  /// <summary>True when the input envelope carried a body claim and was successfully rehydrated.</summary>
  public bool WasRehydrated { get; init; }

  /// <summary>
  /// When <see cref="MessageBodyOffloadOptions.ActiveCleanup"/> is enabled
  /// AND this result represents a successful rehydrate, carries the claim
  /// the worker should delete after the inbox commit succeeds. Null
  /// otherwise — receivers rely on the provider's storage-level TTL.
  /// </summary>
  public MessageBodyClaim? PendingCleanupClaim { get; init; }

  /// <summary>Builds a pass-through result (input was not a claim envelope).</summary>
  public static RehydrateResult PassThrough(IMessageEnvelope envelope, string? envelopeType)
    => new() { Envelope = envelope, EnvelopeType = envelopeType, IsDeadLetter = false, WasRehydrated = false };

  /// <summary>Builds a rehydrated result (input was a claim envelope; the body was downloaded + deserialized successfully).</summary>
  public static RehydrateResult Rehydrated(IMessageEnvelope envelope, string envelopeType, MessageBodyClaim? pendingCleanupClaim = null)
    => new() {
      Envelope = envelope,
      EnvelopeType = envelopeType,
      IsDeadLetter = false,
      WasRehydrated = true,
      PendingCleanupClaim = pendingCleanupClaim
    };

  /// <summary>Builds a dead-letter result (rehydrate failed and the message MUST NOT be processed).</summary>
  /// <param name="reason">Why the rehydrate failed.</param>
  /// <param name="description">Human-readable detail.</param>
  /// <param name="rawBody">The downloaded original body, when the failure came after download.</param>
  public static RehydrateResult DeadLetter(MessageFailureReason reason, string description, string? rawBody = null)
    => new() { IsDeadLetter = true, FailureReason = reason, FailureDescription = description, RawBody = rawBody };
}
