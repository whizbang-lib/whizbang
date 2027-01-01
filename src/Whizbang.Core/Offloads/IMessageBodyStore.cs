// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Offloads;

/// <summary>
/// A pluggable body store for the offload (claim-check) feature. When the
/// send-side offload strategy detects that a message body exceeds the
/// configured threshold, it calls <see cref="UploadAsync"/> on the active
/// store, substitutes the body with a <see cref="MessageBodyClaim"/>, and
/// sends the small envelope on the wire. The receive-side resolver looks
/// up the matching store by <see cref="ProviderName"/>, calls
/// <see cref="DownloadAsync"/>, verifies <see cref="MessageBodyClaim.ContentHash"/>,
/// and rehydrates the payload.
/// </summary>
/// <remarks>
/// <para>
/// Provider impls live in their own projects (parallel to the
/// <c>Whizbang.Transports.*</c> pattern) so consumers reference only the
/// providers they use. Built-in: <c>Whizbang.Offloads.InMemory</c> (dev/test),
/// <c>Whizbang.Storage.AzureBlob</c> (production, Azurite + live).
/// </para>
/// <para>
/// All three operations accept an optional per-call options record. Providers
/// MUST tolerate <c>null</c> (no options → provider defaults) and MUST honor
/// the keys/fields they document; unknown <c>ProviderHints</c> are ignored.
/// </para>
/// </remarks>
/// <docs>fundamentals/offloads/message-body-store</docs>
public interface IMessageBodyStore {
  /// <summary>
  /// Stable identifier for this provider registration. Sender and receiver
  /// MUST register the same <see cref="ProviderName"/> pointing at compatible
  /// underlying storage (same Azure container, same S3 bucket); the receiver
  /// uses this name to resolve the matching store from DI when it sees a
  /// <see cref="MessageBodyClaim"/> on the wire.
  /// </summary>
  string ProviderName { get; }

  /// <summary>
  /// Uploads the body to provider storage and returns a claim ticket the
  /// receiver uses to download.
  /// </summary>
  /// <param name="body">The body bytes to upload. Provider may copy synchronously into its own buffer.</param>
  /// <param name="contentType">MIME type of the body. Preserved in the claim so the receiver can deserialize correctly.</param>
  /// <param name="options">Optional per-call overrides (metadata, TTL, container, provider hints). Null → provider defaults.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The claim ticket. <see cref="MessageBodyClaim.ProviderName"/> equals this store's <see cref="ProviderName"/>.</returns>
  Task<MessageBodyClaim> UploadAsync(
    ReadOnlyMemory<byte> body,
    string contentType,
    MessageBodyUploadOptions? options = null,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Downloads the body referenced by the claim. Caller verifies
  /// <see cref="MessageBodyClaim.ContentHash"/> against the returned bytes
  /// and dead-letters on mismatch.
  /// </summary>
  /// <param name="claim">The claim ticket, including <see cref="MessageBodyClaim.StorageKey"/>.</param>
  /// <param name="options">Optional per-call overrides (max-bytes cap, provider hints). Null → provider defaults.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The body bytes. Provider may return a view into its own buffer; caller MUST copy if it needs to outlive the call.</returns>
  Task<ReadOnlyMemory<byte>> DownloadAsync(
    MessageBodyClaim claim,
    MessageBodyDownloadOptions? options = null,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Deletes the body referenced by the claim. Provider behavior on
  /// not-found is governed by <see cref="MessageBodyDeleteOptions.IgnoreMissing"/>
  /// (default <c>true</c> — idempotent).
  /// </summary>
  /// <param name="claim">The claim ticket.</param>
  /// <param name="options">Optional per-call overrides. Null → provider defaults (idempotent).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  Task DeleteAsync(
    MessageBodyClaim claim,
    MessageBodyDeleteOptions? options = null,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Reports whether the offload store is reachable — a cheap, non-throwing connectivity signal for the
  /// managed-resource health model (<c>ConnectivityHealthSource</c>). The default returns
  /// <see langword="true"/> (an in-memory/local store is always reachable); a remote store (blob, S3)
  /// overrides it with a lightweight service round-trip. Throwing is treated as unreachable by the caller.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns><see langword="true"/> if the store is reachable.</returns>
  /// <docs>resilience/managed-resource-health</docs>
  ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default)
    => ValueTask.FromResult(true);

  /// <summary>
  /// Whether this store keeps the cipher descriptor it is given at upload (<see cref="MessageBodyUploadOptions.Cipher"/>)
  /// beside the body, returns it from <see cref="DownloadWithDescriptorAsync"/>, and lists and replaces it for a re-wrap
  /// (#2792). The default is <see langword="false"/>: a store written before stored descriptors existed downloads exactly
  /// as before, and receivers use the claim's descriptor. The built-in stores keep it.
  /// </summary>
  /// <docs>fundamentals/security/cryptography#rewrap-command</docs>
  bool StoresCipherDescriptors => false;

  /// <summary>
  /// Downloads the body with the cipher descriptor stored beside it, in one request where the provider allows. The
  /// receiver prefers the stored descriptor over the claim's when it describes the same body, so a body re-wrapped under
  /// a newer key opens once the old key is gone. The default downloads through <see cref="DownloadAsync"/> and returns no
  /// stored descriptor.
  /// </summary>
  /// <param name="claim">The claim ticket.</param>
  /// <param name="options">Optional per-call overrides.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The body bytes and the stored descriptor, or null when none is stored.</returns>
  /// <exception cref="System.Security.Cryptography.CryptographicException">The stored descriptor is unreadable.</exception>
  /// <docs>fundamentals/security/cryptography#rewrap-command</docs>
  async Task<MessageBodyDownload> DownloadWithDescriptorAsync(
      MessageBodyClaim claim, MessageBodyDownloadOptions? options = null, CancellationToken cancellationToken = default)
    => new(await DownloadAsync(claim, options, cancellationToken).ConfigureAwait(false), StoredCipher: null);

  /// <summary>
  /// Lists every stored body with the descriptor kept beside it, for a re-wrap. A body with no stored descriptor is listed
  /// with a null one. The default throws <see cref="NotSupportedException"/>; check <see cref="StoresCipherDescriptors"/>.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/security/cryptography#rewrap-command</docs>
  IAsyncEnumerable<StoredMessageBody> ListStoredBodiesAsync(CancellationToken cancellationToken = default)
    => throw new NotSupportedException($"Body store '{ProviderName}' does not keep cipher descriptors beside its bodies.");

  /// <summary>
  /// Replaces the descriptor kept beside a listed body, leaving the body's bytes untouched, only if the body has not
  /// changed since it was listed (<see cref="StoredMessageBody.Version"/>). The default throws
  /// <see cref="NotSupportedException"/>; check <see cref="StoresCipherDescriptors"/>.
  /// </summary>
  /// <param name="body">The body as listed.</param>
  /// <param name="descriptor">The re-wrapped descriptor.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns><see langword="true"/> when replaced; <see langword="false"/> when the body changed since it was listed.</returns>
  /// <docs>fundamentals/security/cryptography#rewrap-command</docs>
  Task<bool> ReplaceCipherDescriptorAsync(StoredMessageBody body, MessageBodyCipherDescriptor descriptor, CancellationToken cancellationToken = default)
    => throw new NotSupportedException($"Body store '{ProviderName}' does not keep cipher descriptors beside its bodies.");
}

/// <summary>A downloaded body and the cipher descriptor stored beside it.</summary>
/// <param name="Body">The stored bytes; the caller verifies them against the claim's content hash.</param>
/// <param name="StoredCipher">The descriptor kept beside the body, or null when none is stored.</param>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
public sealed record MessageBodyDownload(ReadOnlyMemory<byte> Body, MessageBodyCipherDescriptor? StoredCipher);

/// <summary>A stored body as a re-wrap lists it.</summary>
/// <param name="StorageKey">The body's storage key.</param>
/// <param name="Cipher">The descriptor kept beside it, or null when none is stored.</param>
/// <param name="Version">An opaque version of the stored entry (an ETag), so a replacement is refused if the body changed since it was listed.</param>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
public sealed record StoredMessageBody(string StorageKey, MessageBodyCipherDescriptor? Cipher, string Version);
