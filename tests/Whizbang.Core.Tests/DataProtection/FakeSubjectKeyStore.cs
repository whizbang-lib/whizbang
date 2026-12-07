// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>An in-memory <see cref="ISubjectKeyStore"/> that counts its calls, for the cache and pipeline tests.</summary>
internal sealed class FakeSubjectKeyStore : ISubjectKeyStore {
  private readonly Dictionary<SubjectKeyRef, SubjectKey> _keys = [];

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
      _keys.Where(pair => selector.Matches(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value));

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult<IReadOnlyList<SubjectKeyRef>>([.. _keys.Keys.Where(selector.Matches)]);

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
      SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    selector.ThrowIfOpen();
    Destroyed.Add((selector, dryRun));
    List<SubjectKeyRef> matched = [.. _keys.Keys.Where(selector.Matches)];
    if (!dryRun) {
      foreach (var key in matched) {
        _keys.Remove(key);
      }
    }
    return ValueTask.FromResult<IReadOnlyList<SubjectKeyRef>>(matched);
  }
}
