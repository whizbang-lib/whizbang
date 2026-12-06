// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The pipeline's one way to resolve the keys a payload needs before it is serialized or read: the dispatcher, the event
/// stores and the perspective drain call it, so no application code ever handles a key. A payload whose type has no
/// protected members costs one dictionary lookup and gets <see cref="ProtectedPayloadLease.None"/>.
/// </summary>
/// <remarks>
/// A protected payload with no key store registered fails here, naming its type, instead of being written in plaintext or
/// read as if erased.
/// </remarks>
/// <param name="cache">The key cache, or <see langword="null"/> when the service registers no key store.</param>
/// <param name="cipher">The cipher protected values are sealed with; the built-in AES-GCM cipher when null.</param>
/// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedPayloadLeasesTests.cs</tests>
public sealed class ProtectedPayloadLeases(ISubjectKeyCache? cache = null, IFieldCipher? cipher = null) {
  /// <summary>Leases for a service with no key store: any protected payload fails.</summary>
  public static ProtectedPayloadLeases None { get; } = new();

  private readonly ISubjectKeyCache? _cache = cache;
  private readonly IFieldCipher _cipher = cipher ?? new AesGcmFieldCipher();

  /// <summary>Resolves, creating where needed, the keys writing <paramref name="payload"/> needs.</summary>
  /// <param name="payload">The typed payload about to be serialized.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lease; enter it around the serialization and dispose it after.</returns>
  /// <exception cref="ProtectedDataException">The payload is protected and no key store is registered, or a subject is unset.</exception>
  public async ValueTask<ProtectedPayloadLease> AcquireForWriteAsync(object? payload, CancellationToken cancellationToken = default) {
    if (payload is null || !ProtectedTypes.IsProtected(payload.GetType())) {
      return ProtectedPayloadLease.None;
    }
    var keys = _cacheFor(payload.GetType());
    var lease = await keys.AcquireOrCreateAsync(ProtectedTypes.WriteRefsOf(payload), cancellationToken).ConfigureAwait(false);
    return new ProtectedPayloadLease(lease, _cipher);
  }

  /// <summary>Resolves the keys reading stored or received payloads needs, one lease for the whole batch.</summary>
  /// <param name="payloads">Each payload's type (null when unresolved) and JSON.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lease; enter it around the deserialization and dispose it after.</returns>
  /// <exception cref="ProtectedDataException">A payload is protected and no key store is registered.</exception>
  public async ValueTask<ProtectedPayloadLease> AcquireForReadAsync(
    IEnumerable<(Type? Type, JsonElement Payload)> payloads, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(payloads);
    HashSet<SubjectKeyRef>? refs = null;
    foreach (var (type, payload) in payloads) {
      if (type is null || !ProtectedTypes.IsProtected(type)) {
        continue;
      }
      _cacheFor(type);
      refs ??= [];
      refs.UnionWith(ProtectedTypes.ReadRefsFor(type, [.. ProtectedTypes.SubjectIdsOf(type, payload)]));
    }
    if (refs is null) {
      return ProtectedPayloadLease.None;
    }
    var lease = await _cache!.AcquireAsync(refs, cancellationToken).ConfigureAwait(false);
    return new ProtectedPayloadLease(lease, _cipher);
  }

  /// <summary>Resolves the keys reading one stored or received payload needs.</summary>
  /// <param name="type">The payload's type, or null when unresolved.</param>
  /// <param name="payloadJson">The payload's JSON text.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lease.</returns>
  public async ValueTask<ProtectedPayloadLease> AcquireForReadAsync(Type? type, string payloadJson, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(payloadJson);
    if (type is null || !ProtectedTypes.IsProtected(type)) {
      return ProtectedPayloadLease.None;
    }
    _cacheFor(type);
    using var document = JsonDocument.Parse(payloadJson);
    return await AcquireForReadAsync([(type, document.RootElement)], cancellationToken).ConfigureAwait(false);
  }

  // The cache, or the refusal naming the protected type when the service registers no key store.
  private ISubjectKeyCache _cacheFor(Type type) =>
    _cache ?? throw new ProtectedDataException(
      $"{TypeNameFormatter.DisplayName(type)} has protected members, but no subject key store is registered. Register one "
      + "(for example AddWhizbangSubjectKeyDatabase) so its keys can be resolved; protected values are never written or read "
      + "without their keys.");
}

/// <summary>
/// The keys one serialization or deserialization runs under. <see cref="Enter"/> makes them current for the synchronous
/// serializer call that follows; disposing releases the hold.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedPayloadLeasesTests.cs</tests>
public sealed class ProtectedPayloadLease : IAsyncDisposable {
  /// <summary>The lease of a payload with nothing protected: entering and disposing it do nothing.</summary>
  public static ProtectedPayloadLease None { get; } = new(null, null);

  private readonly IKeyLease? _lease;
  private readonly IFieldCipher? _cipher;

  internal ProtectedPayloadLease(IKeyLease? lease, IFieldCipher? cipher) {
    _lease = lease;
    _cipher = cipher;
  }

  /// <summary>Makes the keys current; dispose the result right after the serializer call.</summary>
  /// <returns>The scope.</returns>
  public IDisposable Enter() => _lease is null ? NoScope.Instance : SubjectKeyLeaseScope.Enter(_lease, _cipher!);

  /// <inheritdoc />
  public ValueTask DisposeAsync() => _lease?.DisposeAsync() ?? ValueTask.CompletedTask;

  private sealed class NoScope : IDisposable {
    public static readonly NoScope Instance = new();

    public void Dispose() {
      // Nothing was entered.
    }
  }
}
