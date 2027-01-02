// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Addressing;

/// <summary>
/// The consumer directory held in process (#2847): the default where no database driver registers its own. It keeps
/// the Postgres store's rules (union of live instances, dwell on the store's clock, generations as counters, the change
/// reported to the one rebuild that made it, silence never removes an entry), so a host without a database behaves as
/// one with it, for one instance.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/InMemoryConsumerDirectoryStoreTests.cs</tests>
public sealed class InMemoryConsumerDirectoryStore : IConsumerDirectoryStore {
  private readonly TimeProvider _time;
  private readonly Func<Guid, bool> _isLive;
  private readonly Lock _gate = new();
  private readonly Dictionary<Guid, InstanceKeepSet> _instances = [];
  private readonly Dictionary<string, OwnSet> _own = new(StringComparer.Ordinal);
  private readonly Dictionary<(string Service, string Kind), (ConsumerDirectoryEntry Entry, DateTimeOffset HeardAt)> _entries = [];
  private readonly Dictionary<string, int> _integrityLevels = new(StringComparer.Ordinal);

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
  public Task<ServiceKeepSet> BuildServiceKeepSetAsync(string serviceName, TimeSpan shrinkDwell, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      if (!_own.TryGetValue(serviceName, out var own)) {
        own = new OwnSet();
        _own[serviceName] = own;
      }
      var live = _instances.Values.Where(i => i.ServiceName == serviceName && _isLive(i.InstanceId)).ToList();
      foreach (var member in _keptBy(live)) {
        own.Members[member] = now;
      }
      foreach (var stale in own.Members.Where(m => m.Value < now && now - m.Value >= shrinkDwell).Select(m => m.Key).ToList()) {
        own.Members.Remove(stale);
      }
      var set = KeepSet.Create(
        own.Members.Keys.Where(k => k.Kind == KeepSetMemberKinds.TYPE).Select(k => k.Name),
        own.Members.Keys.Where(k => k.Kind == KeepSetMemberKinds.NAMESPACE).Select(k => k.Name));
      // A service's first set is generation 1; an empty set before any is not a change.
      var changed = !string.Equals(set.Fingerprint, own.Fingerprint, StringComparison.Ordinal) && (own.Members.Count > 0 || own.Generation > 0);
      if (changed) {
        own.Fingerprint = set.Fingerprint;
        own.Generation++;
      }
      var pending = own.Members.Values.Where(kept => kept < now).ToList();
      TimeSpan? shrinkDueIn = pending.Count == 0 ? null : pending.Min() + shrinkDwell - now;
      var level = live.Count == 0 ? 0 : live.Min(i => i.ProtocolLevel);
      return Task.FromResult(new ServiceKeepSet(serviceName, own.Generation, changed, level, set, shrinkDueIn));
    }
  }

  // An instance that can't say its versions is on the first of each message another one names (#3375).
  private static IEnumerable<(string Kind, string Name)> _keptBy(List<InstanceKeepSet> live) {
    var types = live.SelectMany(static i => i.KeepSet.Types).ToList();
    var assumed = live.Exists(static i => i.ProtocolLevel < AddressedDeliveryProtocol.SAYS_VERSIONS) ? types.Select(ReaderVersions.AsTheFirst).OfType<string>() : [];
    return types.Concat(assumed).Select(static name => (KeepSetMemberKinds.TYPE, name))
      .Concat(live.SelectMany(static i => i.KeepSet.Namespaces).Select(static name => (KeepSetMemberKinds.NAMESPACE, name)));
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      IReadOnlyList<KeepSetMember> members = _own.TryGetValue(serviceName, out var own)
        ? [.. own.Members.Select(m => new KeepSetMember(m.Key.Kind, m.Key.Name, now - m.Value))]
        : [];
      return Task.FromResult(members);
    }
  }

  /// <inheritdoc />
  public Task<bool> RecordEntryAsync(ConsumerDirectoryEntry entry, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(entry);
    var now = _time.GetUtcNow();
    var key = (entry.ServiceName, entry.Kind);
    lock (_gate) {
      if (_entries.TryGetValue(key, out var held) && held.Entry.Generation >= entry.Generation) {
        if (held.Entry.Generation == entry.Generation) {
          _entries[key] = (held.Entry, now);
        }
        return Task.FromResult(false);
      }
      _entries[key] = (entry with { HeardAgo = TimeSpan.Zero }, now);
      return Task.FromResult(true);
    }
  }

  /// <inheritdoc />
  public Task<HeldHashComparison> NoteHeardAsync(
      string serviceName, string kind, string keepSetHash, int protocolLevel, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      if (!_entries.TryGetValue((serviceName, kind), out var held)) {
        return Task.FromResult(HeldHashComparison.Unknown);
      }
      _entries[(serviceName, kind)] = (held.Entry with { ProtocolLevel = protocolLevel }, now);
      return Task.FromResult(string.Equals(held.Entry.KeepSetHash, keepSetHash, StringComparison.Ordinal)
        ? HeldHashComparison.Matches
        : HeldHashComparison.Differs);
    }
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_gate) {
      IReadOnlyList<ConsumerDirectoryEntry> entries = [.. _entries.Values
        .OrderBy(e => e.Entry.ServiceName, StringComparer.Ordinal).ThenBy(e => e.Entry.Kind, StringComparer.Ordinal)
        .Select(e => e.Entry with { HeardAgo = now - e.HeardAt })];
      return Task.FromResult(entries);
    }
  }

  /// <inheritdoc />
  public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) {
    lock (_gate) {
      var keys = _entries.Keys.Where(k => k.Service == serviceName).ToList();
      foreach (var key in keys) {
        _entries.Remove(key);
      }
      return Task.FromResult(keys.Count > 0);
    }
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs:AHelloOrAReply_RecordsTheSendersLevel_TheLatestHeard_AndAMissingOneAsNoneAsync</tests>
  public Task RecordIntegrityLevelAsync(string serviceName, int level, CancellationToken cancellationToken) {
    lock (_gate) {
      _integrityLevels[Routing.CommandInboxNaming.NormalizeServiceName(serviceName)] = level;
    }
    return Task.CompletedTask;
  }

  /// <summary>#3067: the integrity capability <paramref name="serviceName"/> last announced, or
  /// <see cref="IntegrityCapability.NONE"/> when it announced none.</summary>
  /// <param name="serviceName">The service, as any of its instances names it.</param>
  /// <returns>The level.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs:AHelloOrAReply_RecordsTheSendersLevel_TheLatestHeard_AndAMissingOneAsNoneAsync</tests>
  public int IntegrityLevelOf(string serviceName) {
    lock (_gate) {
      return _integrityLevels.GetValueOrDefault(Routing.CommandInboxNaming.NormalizeServiceName(serviceName));
    }
  }

  private sealed class OwnSet {
    public long Generation { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public Dictionary<(string Kind, string Name), DateTimeOffset> Members { get; } = [];
  }
}
