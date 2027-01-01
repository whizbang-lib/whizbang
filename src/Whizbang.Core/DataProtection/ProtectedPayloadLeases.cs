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

  /// <summary>
  /// The protected members whose rows are not settled in the form this service writes (#3186): the query guards treat each
  /// as ciphertext until a rebuild has rewritten its rows. The service's one instance, which the Postgres drivers fill.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageConversionsTests.cs:TheLeases_CarryTheServicesConversions_OneSharedInstanceAsync</tests>
  public ProtectedStorageConversions Conversions { get; init; } = new();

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
  /// Everything a message's payload is written with and nothing else is, is entered here: its renamed members' former names
  /// too, while a service may still read them (<see cref="Serialization.FormerNameWriting"/>).
  /// </summary>
  /// <param name="payload">The typed payload about to be serialized.</param>
  /// <returns>Dispose it right after the serializer call; for a payload with nothing protected it does nothing.</returns>
  public IDisposable EnterForWrite(object? payload) =>
    Serialization.FormerNameWriting.WithPayload(payload is null || !ProtectedTypes.IsProtected(payload.GetType())
      ? NoScope.Instance
      : _entered(AcquireForWriteAsync(payload)));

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
  /// How long a synchronous document reader or writer waits for a key that is not cached
  /// (<see cref="DataProtectionOptions.KeyFetchTimeout"/>).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public TimeSpan KeyFetchTimeout { get; init; } = TimeSpan.FromSeconds(10);

  /// <summary>The store index keys are loaded from: the service's key store, set by its registration.</summary>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public ISubjectKeyStore? IndexKeyStore { get; init; }

  private readonly System.Collections.Concurrent.ConcurrentDictionary<ProtectedIndexSlice, SubjectKey> _indexKeys = new();
  private long _blockingFetches;

  /// <summary>
  /// How many times a synchronous document reader or writer of this service had to wait for the key store, because the key it
  /// needed was not cached: zero for a service whose perspective drain and lens queries run asynchronously, which resolve
  /// keys ahead. A count that grows names synchronous lens queries over protected models.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public long BlockingFetches => Interlocked.Read(ref _blockingFetches);

  /// <summary>
  /// Loads, creating where needed, the index keys of <paramref name="slices"/> and keeps them for the life of the service, so
  /// a hashed lookup computes its hash without waiting. The key store startup step loads every slice a protected model
  /// registered in the process declares.
  /// </summary>
  /// <param name="slices">The (class, purpose) pairs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the keys are held.</returns>
  /// <exception cref="ProtectedDataException">No key store is registered.</exception>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public async ValueTask LoadIndexKeysAsync(IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(slices);
    if (slices.Count == 0) {
      return;
    }
    var store = IndexKeyStore ?? throw new ProtectedDataException(
      "A perspective model declares hashed lookups ([Protected(..., Indexed = true)]), but no subject key store is registered "
      + "to hold their index keys. Register one (for example AddWhizbangSubjectKeyDatabase).");
    foreach (var (slice, key) in await store.GetOrCreateIndexKeysAsync(slices, cancellationToken).ConfigureAwait(false)) {
      _indexKeys[slice] = key;
    }
  }

  /// <summary>The index key of <paramref name="slice"/>: held since startup; loaded and kept, waiting, when it is not.</summary>
  internal SubjectKey IndexKeyFor(ProtectedIndexSlice slice) {
    if (_indexKeys.TryGetValue(slice, out var key)) {
      return key;
    }
    _wait(LoadIndexKeysAsync([slice]).AsTask());
    return _indexKeys[slice];
  }

  /// <summary>
  /// Resolves, creating where needed, the keys every protected perspective model member of the subjects <paramref name="payloads"/> name may be
  /// sealed under, in one call, and leaves them cached: what the perspective drain does before it applies a batch, so no
  /// model of those subjects that it loads, applies, snapshots or saves waits for the key store. Only a protected payload
  /// names its subjects; a model whose subject no protected event names waits, bounded by <see cref="KeyFetchTimeout"/>, on
  /// its first save.
  /// </summary>
  /// <param name="payloads">The batch's event payloads; the subjects each protected one names are the batch's subjects.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the keys are cached.</returns>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public async ValueTask PrefetchDocumentKeysAsync(IEnumerable<object?> payloads, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(payloads);
    var slices = ProtectedTypes.DocumentSlices();
    if (_cache is null || slices.Count == 0) {
      return;
    }
    SubjectKeyRef[] refs = [.. payloads.SelectMany(static p => ProtectedTypes.SubjectIdsOf(p) ?? []).Distinct()
      .SelectMany(subject => slices.Select(s => new SubjectKeyRef(subject, s.DataClass, s.Purpose)))];
    if (refs.Length == 0) {
      return;
    }
    (await _cache.AcquireOrCreateAsync(refs, cancellationToken).ConfigureAwait(false)).Dispose();
  }

  /// <summary>
  /// Resolves, creating where needed, the keys <paramref name="model"/>'s sealed members are written under (each member's
  /// own subject, for the members whose storage resolves to ciphertext), in one call, and leaves them cached: what a
  /// perspective runner does with every model it folds before anything serializes it, so no save, snapshot or held row of
  /// it waits for the key store. Completes at once when the keys are cached already.
  /// </summary>
  /// <remarks>
  /// A member whose subject is not set is skipped: writing it reports that. A model that is not a protected perspective
  /// model, or leases with no key store, resolve nothing.
  /// </remarks>
  /// <param name="model">A folded model, or <see langword="null"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the keys are cached.</returns>
  /// <docs>fundamentals/security/subject-data-protection#reading-protected-projections</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedModelKeyPrefetchTests.cs</tests>
  public ValueTask PrefetchModelKeysAsync(object? model, CancellationToken cancellationToken = default) {
    if (_cache is null || model is null || ProtectedTypes.SubjectSlotsOf(model) is not { } subjects) {
      return default;
    }
    var refs = new HashSet<SubjectKeyRef>();
    foreach (var member in ProtectedTypes.MembersOf(model.GetType())) {
      if (member.StorageUnder(DefaultProjectionStorage) == Attributes.ProtectedStorage.Ciphertext
          && ProtectedTypes.SubjectAt(subjects, member.SubjectIndex) is { } subject) {
        refs.Add(new SubjectKeyRef(subject, member.DataClass, member.Purpose));
      }
    }
    if (refs.Count == 0) {
      return default;
    }
    // A cache hit completes at once: the common case, once a stream's first event has been folded.
    var pending = _cache.AcquireOrCreateAsync(refs, cancellationToken);
    if (pending.IsCompletedSuccessfully) {
      pending.Result.Dispose();
      return default;
    }
    return _releasedAsync(pending);
  }

  private static async ValueTask _releasedAsync(ValueTask<IKeyLease> pending) =>
    (await pending.ConfigureAwait(false)).Dispose();

  /// <summary>
  /// Resolves the keys <paramref name="refs"/> name and leaves them cached: what an asynchronous lens query does with the key
  /// references of the rows it read, before it materializes them.
  /// </summary>
  /// <param name="refs">The key references the rows' sealed members name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the keys that exist are cached.</returns>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public async ValueTask PrefetchStoredKeysAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    if (_cache is null || refs.Count == 0) {
      return;
    }
    (await _cache.AcquireAsync(refs, cancellationToken).ConfigureAwait(false)).Dispose();
  }

  /// <summary>
  /// The key <paramref name="reference"/> names, for a document reader that sees one value at a time: a cache hit at once,
  /// a miss waits for the key store, at most <see cref="KeyFetchTimeout"/>. <see langword="null"/> when the store no longer
  /// holds it.
  /// </summary>
  internal SubjectKey? KeyForRead(SubjectKeyRef reference) {
    using var lease = _resolve([reference], create: false);
    return lease[reference];
  }

  /// <summary>
  /// The version <paramref name="version"/> of the key <paramref name="reference"/> names, with the id
  /// <paramref name="dekId"/> (#3089): what a sealed document value pins. <see langword="null"/> when the store no longer
  /// holds it, or holds the key anew under another id.
  /// </summary>
  internal SubjectKey? KeyForRead(SubjectKeyRef reference, Guid dekId, int version) {
    using var lease = _resolve([reference], create: false);
    // #3089: the exact version the value pins; a key held anew under another id was destroyed, so it reads as erased.
    return lease.FindKey(dekId, version);
  }

  /// <summary>The key <paramref name="reference"/> names, created on first use, for a document writer.</summary>
  internal SubjectKey KeyForWrite(SubjectKeyRef reference) {
    using var lease = _resolve([reference], create: true);
    return lease[reference]!;
  }

  // A document reader or writer is synchronous: keys the cache holds are taken at once; any other is fetched from the key
  // store on this thread, counted, and waited for, at most the timeout. Whether the cache holds them is the cache's answer,
  // never whether its acquire has completed: a store whose reply was already waiting completes the acquire of a key that
  // was not cached before anyone looks (#3262).
  private IKeyLease _resolve(SubjectKeyRef[] refs, bool create) {
    var keys = _documentCache();
    if (keys.TryAcquireResident(refs, out var resident)) {
      return resident;
    }
    return create ? _waited(keys.AcquireOrCreateAsync(refs)) : _waited(keys.AcquireAsync(refs));
  }

  private IKeyLease _waited(ValueTask<IKeyLease> fetch) {
    var task = fetch.AsTask();
    _wait(task);
    return task.Result;
  }

  private void _wait(Task task) {
    // Counted before IsCompleted is looked at: a fetch from the key store is a wait however soon it completes (#3262).
    Interlocked.Increment(ref _blockingFetches);
    if (task.IsCompleted) {
#pragma warning disable VSTHRD002 // completed: observes the result or its exception without blocking
      task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
      return;
    }
#pragma warning disable VSTHRD002, S4462, MA0045 // a synchronous serializer cannot await; the wait is bounded
    if (Task.WaitAny([task], KeyFetchTimeout) < 0) {
#pragma warning restore VSTHRD002, S4462, MA0045
      throw new ProtectedDataException(
        $"A protected perspective document's key was not cached, and the key store did not answer within {KeyFetchTimeout}. "
        + "Asynchronous lens queries and the perspective drain resolve keys before they read; a synchronous query cannot.");
    }
#pragma warning disable VSTHRD002 // completed above
    task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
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

  /// <summary>
  /// <see cref="Enter"/>, to write a message's payload: its renamed members are written under their former names too, while a
  /// service may still read them, as <see cref="ProtectedPayloadLeases.EnterForWrite"/> does.
  /// </summary>
  /// <returns>The scope; dispose it right after the serializer call, with no await in between.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherCoverageSweepOutboxTests.cs:PublishToOutboxDynamic_ARenamedMember_IsWrittenUnderItsOldNameTooAsync</tests>
  public IDisposable EnterForWrite() => Serialization.FormerNameWriting.WithPayload(Enter());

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
