// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Offloads;

namespace Whizbang.Offloads.InMemory;

/// <summary>
/// In-memory <see cref="IMessageBodyStore"/> for dev, test, and integration
/// fixtures. Bodies live in a process-local <see cref="ConcurrentDictionary{TKey,TValue}"/>
/// and disappear on restart. NOT suitable for production: bodies aren't
/// shared across processes/services, and there's no durability.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors the role of <c>Whizbang.Transports.InMemory</c> in the transport
/// pattern — fast, deterministic, isolated, and lets the rest of the
/// offload pipeline (send-side strategy, receive-side resolver, composite
/// expansion) be exercised end-to-end without an external blob service.
/// </para>
/// <para>
/// Computes a SHA-256 <see cref="MessageBodyClaim.ContentHash"/> on upload
/// so receivers can verify integrity. Storage keys are UUIDv4 — opaque to
/// callers; only the claim ticket matters.
/// </para>
/// </remarks>
/// <docs>fundamentals/offloads/providers/in-memory</docs>
public sealed class InMemoryMessageBodyStore : IMessageBodyStore {
  private readonly ConcurrentDictionary<string, byte[]> _bodies = new();

  // The descriptor kept beside each sealed body, in its stored form, with a version a replacement must match (#2792).
  private readonly ConcurrentDictionary<string, (string Cipher, long Version)> _descriptors = new();
  private long _nextVersion;

  /// <summary>
  /// Builds a store whose <see cref="ProviderName"/> is supplied by DI.
  /// The DI key registered via <see cref="InMemoryOffloadServiceCollectionExtensions.AddWhizbangInMemoryOffload"/>
  /// is passed through here so the receiver-side resolver can match.
  /// </summary>
  public InMemoryMessageBodyStore([ServiceKey] string providerName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
    ProviderName = providerName;
  }

  /// <inheritdoc />
  public string ProviderName { get; }

  /// <inheritdoc />
  public Task<MessageBodyClaim> UploadAsync(
      ReadOnlyMemory<byte> body,
      string contentType,
      MessageBodyUploadOptions? options = null,
      CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();
    ArgumentException.ThrowIfNullOrWhiteSpace(contentType);

    var storageKey = $"inmemory://{Guid.NewGuid():N}";
    var copy = body.ToArray();          // own the bytes — caller's memory may be pooled/recycled
    _bodies[storageKey] = copy;
    if (options?.Cipher is { } descriptor) {
      _descriptors[storageKey] = (MessageBodyCipherDescriptorCodec.Encode(descriptor), Interlocked.Increment(ref _nextVersion));
    }

    var hashBytes = SHA256.HashData(copy);
    var contentHash = "sha256-" + Convert.ToHexString(hashBytes);

    var claim = new MessageBodyClaim(
      ProviderName: ProviderName,
      StorageKey: storageKey,
      Size: copy.Length,
      ContentHash: contentHash,
      ContentType: contentType,
      UploadedAt: DateTimeOffset.UtcNow);

    return Task.FromResult(claim);
  }

  /// <inheritdoc />
  public Task<ReadOnlyMemory<byte>> DownloadAsync(
      MessageBodyClaim claim,
      MessageBodyDownloadOptions? options = null,
      CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();
    ArgumentNullException.ThrowIfNull(claim);

    if (!_bodies.TryGetValue(claim.StorageKey, out var body)) {
      throw new InvalidOperationException(
        $"In-memory body not found for storage key '{claim.StorageKey}'. " +
        "This indicates either a restart between upload and download, or a producer/consumer running in different processes — InMemoryMessageBodyStore is single-process only.");
    }

    if (options?.MaxBytes is long max && body.Length > max) {
      throw new InvalidOperationException(
        $"Body size {body.Length} exceeds requested MaxBytes cap {max}.");
    }

    return Task.FromResult<ReadOnlyMemory<byte>>(body);
  }

  /// <inheritdoc />
  public bool StoresCipherDescriptors => true;

  /// <inheritdoc />
  public async Task<MessageBodyDownload> DownloadWithDescriptorAsync(
      MessageBodyClaim claim,
      MessageBodyDownloadOptions? options = null,
      CancellationToken cancellationToken = default) {
    var body = await DownloadAsync(claim, options, cancellationToken).ConfigureAwait(false);
    var stored = _descriptors.TryGetValue(claim.StorageKey, out var entry) ? entry.Cipher : null;
    return new MessageBodyDownload(body, MessageBodyCipherDescriptorCodec.Decode(stored));
  }

  /// <inheritdoc />
  public async IAsyncEnumerable<StoredMessageBody> ListStoredBodiesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) {
    foreach (var storageKey in _bodies.Keys) {
      cancellationToken.ThrowIfCancellationRequested();
      var (cipher, version) = _descriptors.TryGetValue(storageKey, out var entry) ? entry : (null, 0L);
      yield return new StoredMessageBody(storageKey, MessageBodyCipherDescriptorCodec.Decode(cipher), version.ToString(CultureInfo.InvariantCulture));
    }
    await Task.CompletedTask.ConfigureAwait(false);
  }

  /// <inheritdoc />
  public Task<bool> ReplaceCipherDescriptorAsync(StoredMessageBody body, MessageBodyCipherDescriptor descriptor, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(body);
    ArgumentNullException.ThrowIfNull(descriptor);
    if (!_bodies.ContainsKey(body.StorageKey) || !_descriptors.TryGetValue(body.StorageKey, out var current)
        || current.Version.ToString(CultureInfo.InvariantCulture) != body.Version) {
      return Task.FromResult(false);
    }
    var replaced = _descriptors.TryUpdate(body.StorageKey,
      (MessageBodyCipherDescriptorCodec.Encode(descriptor), Interlocked.Increment(ref _nextVersion)), current);
    return Task.FromResult(replaced);
  }

  /// <inheritdoc />
  public Task DeleteAsync(
      MessageBodyClaim claim,
      MessageBodyDeleteOptions? options = null,
      CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();
    ArgumentNullException.ThrowIfNull(claim);

    var removed = _bodies.TryRemove(claim.StorageKey, out _);
    _descriptors.TryRemove(claim.StorageKey, out _);
    var ignoreMissing = options?.IgnoreMissing ?? new MessageBodyDeleteOptions().IgnoreMissing;
    if (!removed && !ignoreMissing) {
      throw new InvalidOperationException(
        $"In-memory body not found for storage key '{claim.StorageKey}' and IgnoreMissing=false.");
    }
    return Task.CompletedTask;
  }
}
