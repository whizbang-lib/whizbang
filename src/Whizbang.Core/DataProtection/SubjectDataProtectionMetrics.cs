// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Subject data protection's instruments (#3009), on the <see cref="METER_NAME"/> meter: erasure requests by level and
/// origin, keys destroyed, what each service's erasure cascade cleared, how far the service is behind the key store's
/// erasure feed, whether its cascade is stalled, key cache hits and misses, and synchronous key fetches that had to wait.
/// Every series exists at zero from construction, so a dashboard can tell "none yet" from "not reporting".
/// </summary>
/// <docs>operations/observability/metrics#subject-data-protection</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectDataProtectionMetricsTests.cs</tests>
public sealed class SubjectDataProtectionMetrics {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The meter's name.</summary>
  public const string METER_NAME = "Whizbang.DataProtection";

  /// <summary>The tag naming how wide an erasure was: <c>subject</c>, <c>class</c>, <c>purpose</c> or <c>selector</c>.</summary>
  public const string LEVEL_TAG = "level";

  /// <summary>The tag naming why an erasure ran: <c>on_demand</c>, <c>scheduled</c> or <c>retention</c>.</summary>
  public const string ORIGIN_TAG = "origin";

  /// <summary>Erasures requested (dry runs excluded), by level and origin.</summary>
  public const string ERASURE_REQUESTS = "whizbang.data_protection.erasure.requests";

  /// <summary>Subject keys destroyed, by origin.</summary>
  public const string KEYS_DESTROYED = "whizbang.data_protection.erasure.keys_destroyed";

  /// <summary>Perspective streams this service's cascade rebuilt redacted.</summary>
  public const string STREAMS_REBUILT = "whizbang.data_protection.cascade.streams_rebuilt";

  /// <summary>Perspective rows this service's cascade redacted in place.</summary>
  public const string ROWS_REDACTED = "whizbang.data_protection.cascade.rows_redacted";

  /// <summary>Ephemeral perspective rows this service's cascade purged.</summary>
  public const string ROWS_PURGED = "whizbang.data_protection.cascade.rows_purged";

  /// <summary>Perspective snapshots this service's cascade redacted.</summary>
  public const string SNAPSHOTS_REDACTED = "whizbang.data_protection.cascade.snapshots_redacted";

  /// <summary>Perspective rows whose keyed hashes this service's cascade cleared.</summary>
  public const string HASHES_CLEARED = "whizbang.data_protection.cascade.hashes_cleared";

  /// <summary>Erasures in the feed this service has not cascaded yet, as of its last completed poll.</summary>
  public const string CASCADE_LAG = "whizbang.data_protection.cascade.lag";

  /// <summary>Seconds since the key store committed the erasure whose cascade is failing; zero when none is.</summary>
  public const string CASCADE_LAG_AGE = "whizbang.data_protection.cascade.lag.age";

  /// <summary>1 while an erasure's cascade is failing in this instance, 0 otherwise.</summary>
  public const string CASCADE_STALLED = "whizbang.data_protection.cascade.stalled";

  /// <summary>Keys an acquire found resident in this instance's key cache.</summary>
  public const string KEY_CACHE_HITS = "whizbang.data_protection.key_cache.hits";

  /// <summary>Keys an acquire had to ask the key store for.</summary>
  public const string KEY_CACHE_MISSES = "whizbang.data_protection.key_cache.misses";

  /// <summary>Synchronous document reads or writes that had to wait for the key store.</summary>
  public const string KEY_FETCH_WAITS = "whizbang.data_protection.key_fetch.waits";

  /// <summary>Erasure notifications the central service published on the broker after a destroy (#3066).</summary>
  public const string NOTICES_PUBLISHED = "whizbang.data_protection.erasure.notices_published";

  /// <summary>Erasure notifications the central service could not publish; the feed and polling still reach every service.</summary>
  public const string NOTICE_PUBLISH_FAILURES = "whizbang.data_protection.erasure.notice_publish_failures";

  /// <summary>Erasure notifications this service received from the broker, each of which only wakes its follower.</summary>
  public const string NOTICES_RECEIVED = "whizbang.data_protection.erasure.notices_received";

  /// <summary>Keys re-wrapped under the current key encryption key by a rotation or a backend migration (#3089).</summary>
  public const string KEYS_REWRAPPED = "whizbang.data_protection.keys.rewrapped";

  /// <summary>New data-key versions a rotation made (#3089).</summary>
  public const string KEY_VERSIONS_CREATED = "whizbang.data_protection.keys.versions_created";

  /// <summary>Documents a re-encryption sealed again under the current key versions, tagged by kind (#3089).</summary>
  public const string DOCUMENTS_REENCRYPTED = "whizbang.data_protection.reencryption.documents";

  /// <summary>The age of the oldest key encryption key wrap in use (#3089).</summary>
  public const string KEK_OLDEST_AGE = "whizbang.data_protection.kek.oldest_age";

  /// <summary>The tag naming where a re-encrypted document is stored: event, row or snapshot.</summary>
  public const string KIND_TAG = "kind";
#pragma warning restore CA1707

  private static readonly SubjectErasureLevel[] _levels = Enum.GetValues<SubjectErasureLevel>();
  private static readonly SubjectErasureOrigin[] _origins = Enum.GetValues<SubjectErasureOrigin>();
  private readonly long[] _requests = new long[_levels.Length * _origins.Length];
  private readonly long[] _keys = new long[_origins.Length];
  private readonly TimeProvider _time;
  private long _rebuilt;
  private long _redacted;
  private long _purged;
  private long _snapshots;
  private long _hashes;
  private long _lag;
  private long _noticesPublished;
  private long _noticePublishFailures;
  private long _noticesReceived;
  private long _stalledSinceTicks = NOT_STALLED;
  private Func<(long Hits, long Misses)> _keyCache = static () => (0, 0);
  private Func<long> _keyFetchWaits = static () => 0;
  private long _rewrapped;
  private long _versionsCreated;
  private readonly long[] _reencrypted = new long[Enum.GetValues<SealedDocumentKind>().Length];
  private long _oldestWrapTicks = NOT_STALLED;

  private const long NOT_STALLED = -1;
  private const string KEY_UNIT = "{key}";

  /// <summary>Creates the instruments.</summary>
  /// <param name="meterFactory">The meter factory.</param>
  /// <param name="timeProvider">The clock a stalled cascade's age is read on; the system clock when <see langword="null"/>.</param>
  public SubjectDataProtectionMetrics(IMeterFactory meterFactory, TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(meterFactory);
    _time = timeProvider ?? TimeProvider.System;
    Meter = meterFactory.Create(METER_NAME);
    _ = Meter.CreateObservableCounter(ERASURE_REQUESTS, _observeRequests, unit: "{request}",
      description: "Erasures requested (dry runs excluded), tagged by level (subject, class, purpose, selector) and origin (on_demand, scheduled, retention)");
    _ = Meter.CreateObservableCounter(KEYS_DESTROYED, _observeKeys, unit: KEY_UNIT,
      description: "Subject keys destroyed, tagged by origin");
    _ = Meter.CreateObservableCounter(STREAMS_REBUILT, () => Interlocked.Read(ref _rebuilt), unit: "{stream}",
      description: "Perspective streams this service's erasure cascade rebuilt redacted");
    _ = Meter.CreateObservableCounter(ROWS_REDACTED, () => Interlocked.Read(ref _redacted), unit: "{row}",
      description: "Perspective rows this service's erasure cascade redacted in place");
    _ = Meter.CreateObservableCounter(ROWS_PURGED, () => Interlocked.Read(ref _purged), unit: "{row}",
      description: "Ephemeral perspective rows this service's erasure cascade purged");
    _ = Meter.CreateObservableCounter(SNAPSHOTS_REDACTED, () => Interlocked.Read(ref _snapshots), unit: "{snapshot}",
      description: "Perspective snapshots this service's erasure cascade redacted");
    _ = Meter.CreateObservableCounter(HASHES_CLEARED, () => Interlocked.Read(ref _hashes), unit: "{row}",
      description: "Perspective rows whose keyed hashes this service's erasure cascade cleared");
    _ = Meter.CreateObservableGauge(CASCADE_LAG, () => CascadeLag, unit: "{erasure}",
      description: "Erasures in the key store's feed this service has not cascaded, as of its last completed poll");
    _ = Meter.CreateObservableGauge(CASCADE_LAG_AGE, _observeStalledAge, unit: "s",
      description: "Seconds since the key store committed the erasure whose cascade is failing here; zero when none is");
    _ = Meter.CreateObservableGauge(CASCADE_STALLED, () => Interlocked.Read(ref _stalledSinceTicks) == NOT_STALLED ? 0 : 1,
      description: "1 while an erasure's cascade is failing in this instance, 0 otherwise");
    _ = Meter.CreateObservableCounter(KEY_CACHE_HITS, () => _keyCache().Hits, unit: KEY_UNIT,
      description: "Keys an acquire found resident in this instance's subject key cache");
    _ = Meter.CreateObservableCounter(KEY_CACHE_MISSES, () => _keyCache().Misses, unit: KEY_UNIT,
      description: "Keys an acquire had to ask the subject key store for");
    _ = Meter.CreateObservableCounter(KEY_FETCH_WAITS, () => _keyFetchWaits(), unit: "{wait}",
      description: "Synchronous document reads or writes that had to wait for the subject key store");
    _ = Meter.CreateObservableCounter(NOTICES_PUBLISHED, () => NoticesPublished, unit: "{notice}",
      description: "Erasure notifications the central service published on the broker after a destroy");
    _ = Meter.CreateObservableCounter(NOTICE_PUBLISH_FAILURES, () => NoticePublishFailures, unit: "{notice}",
      description: "Erasure notifications the central service could not publish; the feed and polling still reach every service");
    _ = Meter.CreateObservableCounter(NOTICES_RECEIVED, () => NoticesReceived, unit: "{notice}",
      description: "Erasure notifications this service received, each of which only wakes its erasure follower");
    _ = Meter.CreateObservableCounter(KEYS_REWRAPPED, () => KeysRewrapped, unit: KEY_UNIT,
      description: "Subject keys (every version) and index keys re-wrapped under the current key encryption key by a rotation or a backend migration");
    _ = Meter.CreateObservableCounter(KEY_VERSIONS_CREATED, () => VersionsCreated, unit: "{version}",
      description: "New data-key versions made by rotating subject keys");
    _ = Meter.CreateObservableCounter(DOCUMENTS_REENCRYPTED, _observeReencrypted, unit: "{document}",
      description: "Events, read model rows and snapshots a re-encryption sealed again under the current key versions, tagged by kind");
    _ = Meter.CreateObservableGauge(KEK_OLDEST_AGE, _observeOldestWrapAge, unit: "s",
      description: "Seconds since the oldest key still in the key store was wrapped: how long its key encryption key has been in use; zero until measured");
  }

  /// <summary>Keys re-wrapped so far (#3089).</summary>
  public long KeysRewrapped => Interlocked.Read(ref _rewrapped);

  /// <summary>Data-key versions made so far (#3089).</summary>
  public long VersionsCreated => Interlocked.Read(ref _versionsCreated);

  /// <summary>Documents of <paramref name="kind"/> re-encrypted so far (#3089).</summary>
  /// <param name="kind">Where the documents are stored.</param>
  /// <returns>The count.</returns>
  public long Reencrypted(SealedDocumentKind kind) => Interlocked.Read(ref _reencrypted[(int)kind]);

  /// <summary>Counts keys re-wrapped (#3089).</summary>
  /// <param name="keys">How many.</param>
  public void CountRewrapped(long keys) => Interlocked.Add(ref _rewrapped, keys);

  /// <summary>Counts data-key versions a rotation made (#3089).</summary>
  /// <param name="versions">How many.</param>
  public void CountVersionsCreated(long versions) => Interlocked.Add(ref _versionsCreated, versions);

  /// <summary>Counts documents a re-encryption sealed again (#3089).</summary>
  /// <param name="kind">Where they are stored.</param>
  /// <param name="documents">How many.</param>
  public void CountReencrypted(SealedDocumentKind kind, long documents) => Interlocked.Add(ref _reencrypted[(int)kind], documents);

  /// <summary>
  /// Records when the oldest key still in the key store was wrapped (#3089), or, with <see langword="null"/>, that it holds
  /// none. The key store measures it when it starts and with each re-wrap status.
  /// </summary>
  /// <param name="wrappedAt">When the oldest wrap was made, or <see langword="null"/>.</param>
  public void RecordOldestWrap(DateTimeOffset? wrappedAt) =>
    Interlocked.Exchange(ref _oldestWrapTicks, wrappedAt is { } at ? at.UtcTicks : NOT_STALLED);

  /// <summary>When the oldest key still in the key store was wrapped, as last measured; <see langword="null"/> when unknown (#3089).</summary>
  public DateTimeOffset? OldestWrapAt => Interlocked.Read(ref _oldestWrapTicks) is var ticks && ticks != NOT_STALLED
    ? new DateTimeOffset(ticks, TimeSpan.Zero)
    : null;

  /// <summary>The meter the instruments are on.</summary>
  public Meter Meter { get; }

  /// <summary>The erasures in the feed the service had not cascaded at its last completed poll.</summary>
  public long CascadeLag => Interlocked.Read(ref _lag);

  /// <summary>The <see cref="LEVEL_TAG"/> value of <paramref name="level"/>.</summary>
  /// <param name="level">The level.</param>
  /// <returns>The tag value.</returns>
  public static string LevelTag(SubjectErasureLevel level) => level switch {
    SubjectErasureLevel.Subject => "subject",
    SubjectErasureLevel.Class => "class",
    SubjectErasureLevel.Purpose => "purpose",
    _ => "selector",
  };

  /// <summary>Counts one erasure (never a dry run) and the keys it destroyed.</summary>
  /// <param name="level">How wide it was.</param>
  /// <param name="origin">Why it ran.</param>
  /// <param name="keysDestroyed">The keys it destroyed.</param>
  public void CountErasure(SubjectErasureLevel level, SubjectErasureOrigin origin, int keysDestroyed) {
    Interlocked.Increment(ref _requests[_slot(level, origin)]);
    Interlocked.Add(ref _keys[(int)origin], keysDestroyed);
  }

  /// <summary>Erasures counted at <paramref name="level"/> and <paramref name="origin"/> so far.</summary>
  /// <param name="level">The level.</param>
  /// <param name="origin">The origin.</param>
  /// <returns>The count.</returns>
  public long ErasureRequests(SubjectErasureLevel level, SubjectErasureOrigin origin) => Interlocked.Read(ref _requests[_slot(level, origin)]);

  /// <summary>Keys destroyed by erasures of <paramref name="origin"/> so far.</summary>
  /// <param name="origin">The origin.</param>
  /// <returns>The count.</returns>
  public long KeysDestroyed(SubjectErasureOrigin origin) => Interlocked.Read(ref _keys[(int)origin]);

  /// <summary>Counts what one completed cascade cleared.</summary>
  /// <param name="outcome">What the cascade did.</param>
  public void CountCascade(SubjectErasureOutcome outcome) {
    ArgumentNullException.ThrowIfNull(outcome);
    Interlocked.Add(ref _rebuilt, outcome.StreamsRebuilt);
    Interlocked.Add(ref _redacted, outcome.RowsRedacted);
    Interlocked.Add(ref _purged, outcome.RowsPurged);
    Interlocked.Add(ref _snapshots, outcome.SnapshotsRedacted);
    Interlocked.Add(ref _hashes, outcome.HashesCleared);
  }

  /// <summary>
  /// Records where a completed poll left the service: the feed's head less the service's cursor, or less what this
  /// instance has evicted through when the service keeps no ledger.
  /// </summary>
  /// <param name="progress">The poll's progress.</param>
  public void RecordPoll(SubjectErasureFollowerProgress progress) {
    ArgumentNullException.ThrowIfNull(progress);
    Interlocked.Exchange(ref _lag, Math.Max(0, progress.Head - (progress.Cursor ?? progress.EvictedThrough)));
  }

  /// <summary>
  /// Records that the cascade of an erasure committed at <paramref name="erasedAt"/> failed, or, with
  /// <see langword="null"/>, that a cascade completed.
  /// </summary>
  /// <param name="erasedAt">When the key store committed the erasure whose cascade failed, or <see langword="null"/>.</param>
  public void RecordStalled(DateTimeOffset? erasedAt) =>
    Interlocked.Exchange(ref _stalledSinceTicks, erasedAt is { } at ? at.UtcTicks : NOT_STALLED);

  /// <summary>Reads the key cache's hits and misses from <paramref name="read"/>.</summary>
  /// <param name="read">The cache's counts.</param>
  public void ObserveKeyCache(Func<(long Hits, long Misses)> read) => _keyCache = read ?? throw new ArgumentNullException(nameof(read));

  /// <summary>Reads the synchronous key fetches that had to wait from <paramref name="read"/>.</summary>
  /// <param name="read">The count.</param>
  public void ObserveKeyFetchWaits(Func<long> read) => _keyFetchWaits = read ?? throw new ArgumentNullException(nameof(read));

  /// <summary>Erasure notifications published so far.</summary>
  public long NoticesPublished => Interlocked.Read(ref _noticesPublished);

  /// <summary>Erasure notifications that could not be published so far.</summary>
  public long NoticePublishFailures => Interlocked.Read(ref _noticePublishFailures);

  /// <summary>Erasure notifications received so far.</summary>
  public long NoticesReceived => Interlocked.Read(ref _noticesReceived);

  /// <summary>Counts one erasure notification published on the broker.</summary>
  public void CountNoticePublished() => Interlocked.Increment(ref _noticesPublished);

  /// <summary>Counts one erasure notification that could not be published.</summary>
  public void CountNoticePublishFailed() => Interlocked.Increment(ref _noticePublishFailures);

  /// <summary>Counts one erasure notification received from the broker.</summary>
  public void CountNoticeReceived() => Interlocked.Increment(ref _noticesReceived);

  private static int _slot(SubjectErasureLevel level, SubjectErasureOrigin origin) => ((int)level * _origins.Length) + (int)origin;

  private double _observeOldestWrapAge() {
    var since = Interlocked.Read(ref _oldestWrapTicks);
    return since == NOT_STALLED ? 0 : Math.Max(0, (_time.GetUtcNow().UtcTicks - since) / (double)TimeSpan.TicksPerSecond);
  }

  private IEnumerable<Measurement<long>> _observeReencrypted() {
    foreach (var kind in Enum.GetValues<SealedDocumentKind>()) {
      yield return new Measurement<long>(Reencrypted(kind), new KeyValuePair<string, object?>(KIND_TAG, kind switch {
        SealedDocumentKind.Event => "event",
        SealedDocumentKind.Row => "row",
        _ => "snapshot",
      }));
    }
  }

  private double _observeStalledAge() {
    var since = Interlocked.Read(ref _stalledSinceTicks);
    return since == NOT_STALLED ? 0 : Math.Max(0, (_time.GetUtcNow().UtcTicks - since) / (double)TimeSpan.TicksPerSecond);
  }

  private IEnumerable<Measurement<long>> _observeRequests() {
    foreach (var level in _levels) {
      foreach (var origin in _origins) {
        yield return new Measurement<long>(ErasureRequests(level, origin),
          new KeyValuePair<string, object?>(LEVEL_TAG, LevelTag(level)),
          new KeyValuePair<string, object?>(ORIGIN_TAG, SubjectErasureOrigins.NameOf(origin)));
      }
    }
  }

  private IEnumerable<Measurement<long>> _observeKeys() {
    foreach (var origin in _origins) {
      yield return new Measurement<long>(KeysDestroyed(origin), new KeyValuePair<string, object?>(ORIGIN_TAG, SubjectErasureOrigins.NameOf(origin)));
    }
  }
}
