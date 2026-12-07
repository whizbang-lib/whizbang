// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Messaging;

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
/// <param name="cipher">The cipher protected values are sealed with (the registered <see cref="IFieldCipher"/>, by default
/// <see cref="AesGcmFieldCipher"/>).</param>
/// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedPayloadLeasesTests.cs</tests>
public sealed class ProtectedPayloadLeases(ISubjectKeyCache? cache, IFieldCipher cipher) {
  /// <summary>Leases for a service with no key store: any protected payload fails.</summary>
  public static ProtectedPayloadLeases None { get; } = new(null, new AesGcmFieldCipher());

  /// <summary>
  /// The leases <paramref name="services"/> registers (every service gets them from <c>AddWhizbang</c>), or
  /// <see cref="None"/> for a container built without them, so a protected payload there fails instead of being written or
  /// read in plaintext.
  /// </summary>
  /// <param name="services">The container or scope to resolve from.</param>
  /// <returns>The registered leases, or <see cref="None"/>.</returns>
  public static ProtectedPayloadLeases From(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return services.GetService(typeof(ProtectedPayloadLeases)) as ProtectedPayloadLeases ?? None;
  }

  /// <summary>
  /// The service's <c>Whizbang:DataProtection:DefaultProjectionStorage</c>: how a protected member of a perspective model
  /// that names no storage of its own is written.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageTests.cs</tests>
  public Attributes.ProtectedStorage DefaultProjectionStorage { get; init; } = Attributes.ProtectedStorage.Ciphertext;

  private readonly ISubjectKeyCache? _cache = cache;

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
    return new ProtectedPayloadLease(lease, Cipher);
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
    return new ProtectedPayloadLease(lease, Cipher);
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

  /// <summary>
  /// Enters the keys writing <paramref name="payload"/> needs for the synchronous serializer call that follows: the entry
  /// the envelope serializer and the event stores use. A cache hit completes at once; a miss waits for the key store.
  /// </summary>
  /// <param name="payload">The typed payload about to be serialized.</param>
  /// <returns>Dispose it right after the serializer call; for a payload with nothing protected it does nothing.</returns>
  public IDisposable EnterForWrite(object? payload) =>
    payload is null || !ProtectedTypes.IsProtected(payload.GetType())
      ? NoScope.Instance
      : _entered(AcquireForWriteAsync(payload));

  /// <summary>Enters the keys reading one stored or received payload needs, for the synchronous deserializer call that follows.</summary>
  /// <param name="type">The payload's type, or null when unresolved.</param>
  /// <param name="payloadJson">The payload's JSON text.</param>
  /// <returns>Dispose it right after the deserializer call.</returns>
  public IDisposable EnterForRead(Type? type, string payloadJson) =>
    type is null || !ProtectedTypes.IsProtected(type) ? NoScope.Instance : _entered(AcquireForReadAsync(type, payloadJson));

  /// <summary>Enters the keys reading one stored or received payload needs, for the synchronous deserializer call that follows.</summary>
  /// <param name="type">The payload's type, or null when unresolved.</param>
  /// <param name="payload">The payload as JSON.</param>
  /// <returns>Dispose it right after the deserializer call.</returns>
  public IDisposable EnterForRead(Type? type, JsonElement payload) =>
    type is null || !ProtectedTypes.IsProtected(type) ? NoScope.Instance : _entered(AcquireForReadAsync([(type, payload)]));

  /// <summary>
  /// Resolves, in one call, the keys reading a batch of fetched stream events needs: the perspective drain's prefetch, so
  /// the event store's own per-row entry finds every key cached.
  /// </summary>
  /// <param name="rows">The fetched rows.</param>
  /// <param name="eventTypes">The event types the reader knows, which resolve each row's stored type name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lease; enter it around the deserialization and dispose it after.</returns>
  public async ValueTask<ProtectedPayloadLease> AcquireForStreamEventsAsync(
    IReadOnlyList<Messaging.StreamEventData> rows, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(rows);
    ArgumentNullException.ThrowIfNull(eventTypes);
    var typeMap = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);
    var parsed = new List<JsonDocument>();
    try {
      var payloads = new List<(Type?, JsonElement)>();
      foreach (var row in rows) {
        // Only a protected type's body is parsed: its subject ids are read from it.
        if (EventTypeMatchingHelper.TryResolveType(typeMap, row.EventType, out var type) && ProtectedTypes.IsProtected(type)) {
          var document = JsonDocument.Parse(row.EventData);
          parsed.Add(document);
          payloads.Add((type, document.RootElement));
        }
      }
      return await AcquireForReadAsync(payloads, cancellationToken).ConfigureAwait(false);
    } finally {
      foreach (var document in parsed) {
        document.Dispose();
      }
    }
  }

  /// <summary>
  /// The perspective drain's prefetch: <see cref="AcquireForStreamEventsAsync"/> when a key store is registered, and nothing
  /// otherwise, so a protected row with no key store fails on its own when it is read, not the batch it arrived in.
  /// </summary>
  /// <param name="rows">The fetched rows.</param>
  /// <param name="eventTypes">The event types the reader knows.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lease to hold while the rows are read.</returns>
  public ValueTask<ProtectedPayloadLease> PrefetchForStreamEventsAsync(
      IReadOnlyList<Messaging.StreamEventData> rows, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
    _cache is null
      ? ValueTask.FromResult(ProtectedPayloadLease.None)
      : AcquireForStreamEventsAsync(rows, eventTypes, cancellationToken);

  /// <summary>The cipher protected values are sealed and opened with.</summary>
  internal IFieldCipher Cipher { get; } = cipher ?? throw new ArgumentNullException(nameof(cipher));

  /// <summary>
  /// The key <paramref name="reference"/> names, for a document reader that sees one value at a time: a cache hit at once,
  /// a miss waits for the key store. <see langword="null"/> when the store no longer holds it.
  /// </summary>
  internal SubjectKey? KeyForRead(SubjectKeyRef reference) {
    using var lease = _waitFor(_documentCache().AcquireAsync([reference]));
    return lease[reference];
  }

  /// <summary>The key <paramref name="reference"/> names, created on first use, for a document writer.</summary>
  internal SubjectKey KeyForWrite(SubjectKeyRef reference) {
    using var lease = _waitFor(_documentCache().AcquireOrCreateAsync([reference]));
    return lease[reference]!;
  }

  // A document reader or writer is synchronous: a cache hit has completed already, a miss waits for the key store.
  private static IKeyLease _waitFor(ValueTask<IKeyLease> pending) {
#pragma warning disable VSTHRD002, S4462 // a synchronous serializer cannot await: a cache hit has completed already
    return pending.AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, S4462
  }

  private ISubjectKeyCache _documentCache() =>
    _cache ?? throw new ProtectedDataException(
      "A perspective document has sealed protected members, but no subject key store is registered. Register one (for "
      + "example AddWhizbangSubjectKeyDatabase) so its keys can be resolved; protected values are never written or read "
      + "without their keys.");

  // A lease entered for the synchronous serializer call that follows. The pipeline's serializers are synchronous, so a key
  // that is not cached is waited for here; the dispatcher and the drain resolve keys ahead, so this is usually a cache hit,
  // which completes at once.
  private static EnteredLease _entered(ValueTask<ProtectedPayloadLease> pending) {
#pragma warning disable VSTHRD002, S4462 // a synchronous serializer cannot await: a cache hit has completed already
    var lease = pending.AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, S4462
    return new EnteredLease(lease, lease.Enter());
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
public sealed class ProtectedPayloadLease : IAsyncDisposable, IDisposable {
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

  /// <inheritdoc />
  public void Dispose() => _lease?.Dispose();
}

/// <summary>A lease entered for one synchronous serializer call; disposing exits the scope, then releases the hold.</summary>
internal sealed class EnteredLease(ProtectedPayloadLease lease, IDisposable scope) : IDisposable {
  public void Dispose() {
    scope.Dispose();
    lease.Dispose();
  }
}

/// <summary>The scope of a payload with nothing protected.</summary>
internal sealed class NoScope : IDisposable {
  public static readonly NoScope Instance = new();

  public void Dispose() {
    // Nothing was entered.
  }
}
