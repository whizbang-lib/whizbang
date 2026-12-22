// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.DataProtection;

/// <summary>The built-in <see cref="ISubjectKeyCache"/>.</summary>
/// <param name="store">The key store misses are fetched from, in one bulk call per acquire.</param>
/// <param name="options">The cache settings.</param>
/// <param name="timeProvider">The clock idle expiry is measured on.</param>
/// <docs>fundamentals/security/subject-data-protection#the-key-cache</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
public sealed class SubjectKeyCache(ISubjectKeyStore store, IOptions<SubjectKeyCacheOptions> options, TimeProvider timeProvider)
  : ISubjectKeyCache {
  private readonly ISubjectKeyStore _store = store ?? throw new ArgumentNullException(nameof(store));
  private readonly SubjectKeyCacheOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
  private readonly TimeProvider _clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

  private readonly Lock _gate = new();
  private readonly Dictionary<SubjectKeyRef, Entry> _entries = [];

  private long _hits;
  private long _misses;

  /// <summary>How many keys an acquire found resident so far (#3009).</summary>
  /// <docs>operations/observability/metrics#subject-data-protection</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectDataProtectionMetricsTests.cs</tests>
  public long Hits => Interlocked.Read(ref _hits);

  /// <summary>How many keys an acquire had to ask the key store for so far (#3009).</summary>
  /// <docs>operations/observability/metrics#subject-data-protection</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectDataProtectionMetricsTests.cs</tests>
  public long Misses => Interlocked.Read(ref _misses);

  /// <summary>How many keys are resident.</summary>
  public int Count {
    get {
      lock (_gate) {
        return _entries.Count;
      }
    }
  }

  /// <inheritdoc />
  public ValueTask<IKeyLease> AcquireAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    _acquireAsync(refs, create: false, cancellationToken);

  /// <inheritdoc />
  public ValueTask<IKeyLease> AcquireOrCreateAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    _acquireAsync(refs, create: true, cancellationToken);

  /// <inheritdoc />
  public bool TryAcquireResident(IReadOnlyCollection<SubjectKeyRef> refs, [NotNullWhen(true)] out IKeyLease? lease) {
    ArgumentNullException.ThrowIfNull(refs);
    lock (_gate) {
      _sweep();
      var now = _clock.GetUtcNow();
      foreach (var key in refs) {
        if (!_entries.TryGetValue(key, out var entry) || !_fresh(entry, now)) {
          // Nothing held and nothing counted: the acquire that follows counts every key.
          lease = null;
          return false;
        }
      }
      var held = new Dictionary<SubjectKeyRef, Entry>();
      foreach (var key in refs) {
        _hold(held, key, _entries[key]);
        Interlocked.Increment(ref _hits);
      }
      lease = new Lease(this, held);
      return true;
    }
  }

  /// <inheritdoc />
  public void Revoke(IReadOnlyCollection<SubjectKeyRef> refs) {
    ArgumentNullException.ThrowIfNull(refs);
    lock (_gate) {
      foreach (var key in refs) {
        if (_entries.Remove(key, out var entry)) {
          entry.Revoked = true;
        }
      }
    }
  }

  /// <inheritdoc />
  public void RevokeVersions(IReadOnlyCollection<SubjectKeyVersion> versions) {
    ArgumentNullException.ThrowIfNull(versions);
    lock (_gate) {
      foreach (var version in versions) {
        if (_entries.TryGetValue(version.Key, out var entry)) {
          entry.Retire(version.Version);
        }
      }
    }
  }

  /// <inheritdoc />
  public void Forget(IReadOnlyCollection<SubjectKeyRef> refs) {
    ArgumentNullException.ThrowIfNull(refs);
    lock (_gate) {
      foreach (var key in refs) {
        _entries.Remove(key);
      }
    }
  }

  private async ValueTask<IKeyLease> _acquireAsync(IReadOnlyCollection<SubjectKeyRef> refs, bool create, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(refs);
    var held = new Dictionary<SubjectKeyRef, Entry>();
    List<SubjectKeyRef> missing = [];
    lock (_gate) {
      _sweep();
      var now = _clock.GetUtcNow();
      foreach (var key in refs) {
        // #3089: an entry older than MaxAge is fetched again however hot it is, so another process's rotation reaches it.
        if (_entries.TryGetValue(key, out var entry) && _fresh(entry, now)) {
          _hold(held, key, entry);
          Interlocked.Increment(ref _hits);
        } else {
          missing.Add(key);
          Interlocked.Increment(ref _misses);
        }
      }
    }
    if (missing.Count > 0) {
      var fetched = create
        ? await _store.GetOrCreateManyAsync(missing, cancellationToken).ConfigureAwait(false)
        : await _store.GetManyAsync(missing, cancellationToken).ConfigureAwait(false);
      // #3089: a key past its first version has earlier ones a read may need: asked for once, for those keys alone.
      List<SubjectKeyRef> rotated = [.. fetched.Where(static pair => pair.Value.Version > 1).Select(static pair => pair.Key)];
      var versions = rotated.Count == 0
        ? null
        : await _store.GetKeyVersionsAsync(rotated, cancellationToken).ConfigureAwait(false);
      var fetchedAt = _clock.GetUtcNow();
      lock (_gate) {
        foreach (var (key, current) in fetched) {
          // A concurrent acquire may have added the key meanwhile: hold the resident entry, one per key.
          if (!_entries.TryGetValue(key, out var entry) || fetchedAt - entry.FetchedAt >= _options.MaxAge) {
            entry = new Entry(current, versions?.GetValueOrDefault(key), fetchedAt);
            _entries[key] = entry;
          }
          _hold(held, key, entry);
        }
      }
    }
    return new Lease(this, held);
  }

  // #3089: an entry older than MaxAge is served no more, however hot it is.
  private bool _fresh(Entry entry, DateTimeOffset now) => now - entry.FetchedAt < _options.MaxAge;

  // Under the gate: counts one hold per key per lease.
  private static void _hold(Dictionary<SubjectKeyRef, Entry> held, SubjectKeyRef key, Entry entry) {
    if (held.TryAdd(key, entry)) {
      entry.Holds++;
    }
  }

  // Under the gate: drops every key no lease holds that has been idle for the whole TTL.
  private void _sweep() {
    var now = _clock.GetUtcNow();
    List<SubjectKeyRef>? idle = null;
    foreach (var (key, entry) in _entries) {
      if (entry.Holds == 0 && now - entry.LastTouched >= _options.Ttl) {
        (idle ??= []).Add(key);
      }
    }
    if (idle is not null) {
      foreach (var key in idle) {
        _entries.Remove(key);
      }
    }
  }

  private void _release(Dictionary<SubjectKeyRef, Entry> held) {
    var now = _clock.GetUtcNow();
    lock (_gate) {
      foreach (var entry in held.Values) {
        entry.Holds--;
        entry.LastTouched = now;
      }
    }
  }

  /// <summary>One key: its current version, every version a read may need, and its holds.</summary>
  private sealed class Entry {
    private volatile Dictionary<int, SubjectKey> _versions;

    public Entry(SubjectKey current, IReadOnlyList<SubjectKey>? versions, DateTimeOffset fetchedAt) {
      Key = current;
      FetchedAt = fetchedAt;
      LastTouched = fetchedAt;
      var byVersion = (versions ?? [current]).ToDictionary(static k => k.Version);
      byVersion[current.Version] = current;
      _versions = byVersion;
    }

    public SubjectKey Key { get; }
    public DateTimeOffset FetchedAt { get; }
    public int Holds { get; set; }
    public DateTimeOffset LastTouched { get; set; }
    public bool Revoked { get; set; }

    public SubjectKey? Version(int version) => !Revoked && _versions.TryGetValue(version, out var key) ? key : null;

    // Under the gate: a new map without the version, so a lease reading the old one at the same time is never torn.
    public void Retire(int version) {
      var kept = new Dictionary<int, SubjectKey>(_versions);
      kept.Remove(version);
      _versions = kept;
    }
  }

  private sealed class Lease(SubjectKeyCache owner, Dictionary<SubjectKeyRef, Entry> held) : IKeyLease {
    private readonly Dictionary<Guid, Entry> _byDekId = held.Values.ToDictionary(static entry => entry.Key.DekId);
    private int _released;

    public SubjectKey? this[SubjectKeyRef key] => held.TryGetValue(key, out var entry) ? entry.Version(entry.Key.Version) : null;

    public SubjectKey? FindByDekId(Guid dekId) => _byDekId.TryGetValue(dekId, out var entry) ? entry.Version(entry.Key.Version) : null;

    public SubjectKey? FindKey(Guid dekId, int version) => _byDekId.TryGetValue(dekId, out var entry) ? entry.Version(version) : null;

    public void Dispose() {
      if (Interlocked.Exchange(ref _released, 1) == 0) {
        owner._release(held);
      }
    }

    public ValueTask DisposeAsync() {
      Dispose();
      return ValueTask.CompletedTask;
    }
  }
}
