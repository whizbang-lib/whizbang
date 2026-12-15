// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>An in-memory <see cref="ISubjectKeyStore"/> that counts its calls, for the cache and pipeline tests.</summary>
internal sealed class FakeSubjectKeyStore : ISubjectKeyStore {
  private readonly Dictionary<SubjectKeyRef, SubjectKey> _keys = [];
  private readonly Dictionary<SubjectKeyRef, DateTimeOffset> _createdAt = [];
  private readonly Dictionary<SubjectKeyRef, List<SubjectKey>> _previous = [];

  /// <summary>How many times every version of some keys was asked for (#3089).</summary>
  public int VersionCalls { get; private set; }

  /// <summary>Every version of each key: the retained ones, then the current one.</summary>
  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    VersionCalls++;
    var result = new Dictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>();
    foreach (var key in refs) {
      if (_keys.TryGetValue(key, out var current)) {
        result[key] = [.. _previous.GetValueOrDefault(key) ?? [], current];
      }
    }
    return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>>(result);
  }

  /// <summary>A new version of each key that exists, the current one kept as a previous version.</summary>
  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> RotateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    var result = new Dictionary<SubjectKeyRef, SubjectKey>();
    foreach (var key in refs.Distinct()) {
      if (_keys.TryGetValue(key, out var current)) {
        if (!_previous.TryGetValue(key, out var kept)) {
          kept = [];
          _previous[key] = kept;
        }
        kept.Add(current);
        var next = new SubjectKey(current.DekId, current.Version + 1,
          System.Security.Cryptography.RandomNumberGenerator.GetBytes(SubjectKey.KEY_BYTES)) { CreatedAt = Now };
        _keys[key] = next;
        result[key] = next;
      }
    }
    return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(result);
  }

  /// <summary>Destroys the named previous versions; a current version, or one not held, is left.</summary>
  public ValueTask<IReadOnlyList<SubjectKeyVersion>> RetireVersionsAsync(
      IReadOnlyCollection<SubjectKeyVersion> versions, bool dryRun = false, CancellationToken cancellationToken = default) {
    List<SubjectKeyVersion> removed = [];
    foreach (var version in versions.Distinct()) {
      if (_previous.TryGetValue(version.Key, out var kept) && kept.Find(k => k.Version == version.Version) is { } found) {
        removed.Add(version);
        if (!dryRun) {
          kept.Remove(found);
        }
      }
    }
    return ValueTask.FromResult<IReadOnlyList<SubjectKeyVersion>>(removed);
  }

  /// <summary>The time each new key is created at: what a selector's age bound compares with.</summary>
  public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

  /// <summary>Every selector a describe was asked with.</summary>
  public List<SubjectKeySelector> Described { get; } = [];

  // A selector's axes, and its age bound, which only the store can judge.
  private bool _matches(SubjectKeySelector selector, SubjectKeyRef key) =>
    selector.Matches(key) && (selector.CreatedBefore is not { } before || _createdAt[key] < before);

  /// <summary>Applies a selector's age bound (#3009).</summary>
  public bool SupportsCreatedBefore => true;

  public int GetManyCalls { get; private set; }
  public int GetOrCreateManyCalls { get; private set; }
  public List<IReadOnlyCollection<SubjectKeyRef>> Requested { get; } = [];
  public List<(SubjectKeySelector Selector, bool DryRun)> Destroyed { get; } = [];

  public IReadOnlyCollection<SubjectKeyRef> Held => _keys.Keys;

  private readonly Dictionary<ProtectedIndexSlice, SubjectKey> _indexKeys = [];

  public int IndexKeyCalls { get; private set; }

  public ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
      IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) {
    IndexKeyCalls++;
    var result = new Dictionary<ProtectedIndexSlice, SubjectKey>();
    foreach (var slice in slices) {
      if (!_indexKeys.TryGetValue(slice, out var held)) {
        held = SubjectKey.CreateRandom();
        _indexKeys[slice] = held;
      }
      result[slice] = held;
    }
    return ValueTask.FromResult<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>>(result);
  }

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    GetOrCreateManyCalls++;
    Requested.Add(refs);
    var result = new Dictionary<SubjectKeyRef, SubjectKey>();
    foreach (var key in refs) {
      if (!_keys.TryGetValue(key, out var held)) {
        held = SubjectKey.CreateRandom();
        _keys[key] = held;
        _createdAt[key] = Now;
      }
      result[key] = held;
    }
    return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(result);
  }

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    GetManyCalls++;
    Requested.Add(refs);
    var result = new Dictionary<SubjectKeyRef, SubjectKey>();
    foreach (var key in refs) {
      if (_keys.TryGetValue(key, out var held)) {
        result[key] = held;
      }
    }
    return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(result);
  }

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
      SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(
      _keys.Where(pair => _matches(selector, pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value));

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    Described.Add(selector);
    return ValueTask.FromResult<IReadOnlyList<SubjectKeyRef>>([.. _keys.Keys.Where(key => _matches(selector, key))]);
  }

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
      SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    selector.ThrowIfOpen();
    Destroyed.Add((selector, dryRun));
    List<SubjectKeyRef> matched = [.. _keys.Keys.Where(key => _matches(selector, key))];
    if (!dryRun) {
      foreach (var key in matched) {
        _keys.Remove(key);
        _previous.Remove(key);
      }
      if (matched.Count > 0) {
        _erasures.Add(new SubjectErasure(_erasures.Count + 1, selector, matched, ErasedAt));
      }
    }
    return ValueTask.FromResult<IReadOnlyList<SubjectKeyRef>>(matched);
  }

  private readonly List<SubjectErasure> _erasures = [];

  /// <summary>The time each destroy records.</summary>
  public DateTimeOffset ErasedAt { get; set; } = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

  /// <summary>When set, every feed read throws it: a key store that cannot be reached.</summary>
  public Exception? FeedFailure { get; set; }

  /// <summary>How many times the feed was read.</summary>
  public int FeedReads { get; private set; }

  /// <summary>The erasures recorded so far.</summary>
  public IReadOnlyList<SubjectErasure> Erasures => _erasures;

  public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) {
    FeedReads++;
    return FeedFailure is { } failure ? ValueTask.FromException<long>(failure) : ValueTask.FromResult((long)_erasures.Count);
  }

  public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) {
    FeedReads++;
    return FeedFailure is { } failure
      ? ValueTask.FromException<IReadOnlyList<SubjectErasure>>(failure)
      : ValueTask.FromResult<IReadOnlyList<SubjectErasure>>([.. _erasures.Where(e => e.Sequence > afterSequence).Take(max)]);
  }
}
