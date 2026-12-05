// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Addressing;

/// <summary>
/// The consumer directory held in process (#2847): the default where no database driver registers its own. It keeps
/// the Postgres store's rules (union of live instances, dwell on the store's clock, one claim per window, generations
/// as counters, silence never removes an entry), so a host without a database behaves as one with it, for one instance.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/InMemoryConsumerDirectoryStoreTests.cs</tests>
public sealed class InMemoryConsumerDirectoryStore : IConsumerDirectoryStore {
  private readonly TimeProvider _time;
  private readonly Func<Guid, bool> _isLive;
  private readonly Lock _gate = new();
  private readonly Dictionary<Guid, InstanceKeepSet> _instances = [];
  private readonly Dictionary<string, AdvertiserState> _advertisers = new(StringComparer.Ordinal);
  private readonly Dictionary<string, (ConsumerDirectoryAdvertisement Advertisement, DateTimeOffset HeardAt)> _entries = new(StringComparer.Ordinal);

  /// <summary>Creates the store.</summary>
  /// <param name="timeProvider">The store's clock.</param>
  /// <param name="isLive">Whether an instance is live; every registered instance is, when null (one process).</param>
  public InMemoryConsumerDirectoryStore(TimeProvider timeProvider, Func<Guid, bool>? isLive = null) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    _time = timeProvider;
    _isLive = isLive ?? (static _ => true);
  }

  /// <inheritdoc />
  public Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(keepSet);
    lock (_gate) {
      _instances[keepSet.InstanceId] = keepSet;
    }
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<ServiceKeepSetEntry?> ClaimAdvertisementAsync(
      string serviceName, TimeSpan interval, TimeSpan shrinkDwell, bool force, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      if (!_advertisers.TryGetValue(serviceName, out var advertiser)) {
        advertiser = new AdvertiserState();
        _advertisers[serviceName] = advertiser;
      } else if (!force && now - advertiser.ClaimedAt < interval) {
        return Task.FromResult<ServiceKeepSetEntry?>(null);
      }
      advertiser.ClaimedAt = now;

      var live = _instances.Values.Where(i => i.ServiceName == serviceName && _isLive(i.InstanceId)).ToList();
      foreach (var keepSet in live.Select(instance => instance.KeepSet)) {
        foreach (var type in keepSet.Types) {
          advertiser.Members[(KeepSetMemberKinds.TYPE, type)] = now;
        }
        foreach (var ns in keepSet.Namespaces) {
          advertiser.Members[(KeepSetMemberKinds.NAMESPACE, ns)] = now;
        }
      }
      foreach (var stale in advertiser.Members.Where(m => now - m.Value > shrinkDwell).Select(m => m.Key).ToList()) {
        advertiser.Members.Remove(stale);
      }
      var set = KeepSet.Create(
        advertiser.Members.Keys.Where(k => k.Kind == KeepSetMemberKinds.TYPE).Select(k => k.Name),
        advertiser.Members.Keys.Where(k => k.Kind == KeepSetMemberKinds.NAMESPACE).Select(k => k.Name));
      if (!string.Equals(set.Fingerprint, advertiser.Fingerprint, StringComparison.Ordinal)) {
        advertiser.Fingerprint = set.Fingerprint;
        advertiser.Generation++;
      }
      var level = live.Count == 0 ? 0 : live.Min(i => i.ProtocolLevel);
      return Task.FromResult<ServiceKeepSetEntry?>(new ServiceKeepSetEntry(serviceName, advertiser.Generation, level, set));
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      IReadOnlyList<KeepSetMember> members = _advertisers.TryGetValue(serviceName, out var advertiser)
        ? [.. advertiser.Members.Select(m => new KeepSetMember(m.Key.Kind, m.Key.Name, now - m.Value))]
        : [];
      return Task.FromResult(members);
    }
  }

  /// <inheritdoc />
  public Task<bool> RecordAdvertisementAsync(ConsumerDirectoryAdvertisement advertisement, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(advertisement);
    var now = _time.GetUtcNow();
    lock (_gate) {
      if (_entries.TryGetValue(advertisement.ServiceName, out var held) && held.Advertisement.Generation >= advertisement.Generation) {
        if (held.Advertisement.Generation == advertisement.Generation) {
          _entries[advertisement.ServiceName] = (held.Advertisement, now);
        }
        return Task.FromResult(false);
      }
      _entries[advertisement.ServiceName] = (advertisement, now);
      return Task.FromResult(true);
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      IReadOnlyList<ConsumerDirectoryEntry> entries = [.. _entries.Values.Select(e => new ConsumerDirectoryEntry(
        e.Advertisement.ServiceName, e.Advertisement.Generation, e.Advertisement.ProtocolLevel, e.Advertisement.Types,
        e.Advertisement.Namespaces, e.Advertisement.AddressedTopics, e.Advertisement.Applied, e.Advertisement.Complete, now - e.HeardAt))];
      return Task.FromResult(entries);
    }
  }

  /// <inheritdoc />
  public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) {
    lock (_gate) {
      return Task.FromResult(_entries.Remove(serviceName));
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<string>> RetireSilentAsync(TimeSpan silentFor, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      var silent = _entries.Where(e => now - e.Value.HeardAt > silentFor).Select(e => e.Key).ToList();
      foreach (var service in silent) {
        _entries.Remove(service);
      }
      return Task.FromResult<IReadOnlyList<string>>(silent);
    }
  }

  private sealed class AdvertiserState {
    public DateTimeOffset ClaimedAt { get; set; }
    public long Generation { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public Dictionary<(string Kind, string Name), DateTimeOffset> Members { get; } = [];
  }
}
