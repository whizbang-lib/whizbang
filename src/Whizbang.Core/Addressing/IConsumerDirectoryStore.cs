// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Addressing;

/// <summary>The kinds of entry the consumer directory holds per service (#2847).</summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
public static class ConsumerDirectoryKinds {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>What the service keeps at its receive boundary: consumed, absorbed and runtime-subscribed.</summary>
  public const string CONSUMED = "consumed";

  /// <summary>What the service authors; allowed by the table and unused until #2059.</summary>
  public const string AUTHORED = "authored";
#pragma warning restore CA1707
}

/// <summary>One service's entry as this service holds it.</summary>
/// <param name="ServiceName">The service.</param>
/// <param name="Kind">A <see cref="ConsumerDirectoryKinds"/> value.</param>
/// <param name="Generation">The service's generation for this set: a counter its own database moves when the set changes.</param>
/// <param name="KeepSetHash">The set's hash (<see cref="KeepSet.Fingerprint"/> as the service sent it).</param>
/// <param name="ProtocolLevel">The protocol version this service and that one agreed.</param>
/// <param name="Types">The types it keeps.</param>
/// <param name="Namespaces">The namespaces it keeps whole.</param>
/// <param name="Complete">False when the service sent namespaces in place of some types, to stay under the size cap.</param>
/// <param name="HeardAgo">How long ago, by this service's store clock, it was last heard (on load; ignored on record).</param>
/// <docs>messaging/addressed-delivery#the-directory</docs>
public sealed record ConsumerDirectoryEntry(
  string ServiceName,
  string Kind,
  long Generation,
  string KeepSetHash,
  int ProtocolLevel,
  IReadOnlyList<string> Types,
  IReadOnlyList<string> Namespaces,
  bool Complete,
  TimeSpan HeardAgo);

/// <summary>What one instance keeps, as it registers it.</summary>
/// <param name="InstanceId">The instance.</param>
/// <param name="ServiceName">Its service.</param>
/// <param name="KeepSet">What it keeps.</param>
/// <param name="ProtocolLevel">The newest protocol version it speaks.</param>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
public sealed record InstanceKeepSet(Guid InstanceId, string ServiceName, KeepSet KeepSet, int ProtocolLevel);

/// <summary>A service's own set as its database rebuilt it: the union of its live instances, after the dwell.</summary>
/// <param name="ServiceName">The service.</param>
/// <param name="Generation">The set's generation.</param>
/// <param name="Changed">Whether this rebuild moved the generation: exactly one rebuild sees each change.</param>
/// <param name="ProtocolLevel">The lowest protocol version among its live instances (0 when none is live).</param>
/// <param name="KeepSet">What the service keeps.</param>
/// <param name="ShrinkDueIn">When the next member no live instance keeps leaves, or null when none is pending.</param>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
public sealed record ServiceKeepSet(string ServiceName, long Generation, bool Changed, int ProtocolLevel, KeepSet KeepSet, TimeSpan? ShrinkDueIn);

/// <summary>One member of a service's own set, with how long ago a live instance last kept it (#2060 reads this to
/// decide what no live instance has kept for its own dwell).</summary>
/// <param name="Kind">A <see cref="KeepSetMemberKinds"/> value.</param>
/// <param name="Name">The type or namespace.</param>
/// <param name="SinceLastKept">How long ago, by the store clock, a live instance last kept it; zero while one does.</param>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
public sealed record KeepSetMember(string Kind, string Name, TimeSpan SinceLastKept);

/// <summary>The kinds of <see cref="KeepSetMember"/>.</summary>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
public static class KeepSetMemberKinds {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>A payload type.</summary>
  public const string TYPE = "type";

  /// <summary>A namespace kept whole.</summary>
  public const string NAMESPACE = "namespace";
#pragma warning restore CA1707
}

/// <summary>How a hash a peer sent compares with the one this service holds for it.</summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
public enum HeldHashComparison {
  /// <summary>This service holds no entry for the peer.</summary>
  Unknown,

  /// <summary>The held hash is the one the peer sent.</summary>
  Matches,

  /// <summary>The held hash differs: the peer's set changed since it was stored.</summary>
  Differs,
}

/// <summary>
/// Where a service keeps the consumer directory (#2847, D4): its instances' keep sets, its own set and its dwell, and
/// the entries it heard from every service in the handshake. The default holds them in process; a database driver
/// replaces it with tables in the service's own database.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/InMemoryConsumerDirectoryStoreTests.cs</tests>
public interface IConsumerDirectoryStore {
  /// <summary>Records what an instance keeps, replacing what it kept before.</summary>
  /// <param name="keepSet">The instance's set.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken);

  /// <summary>
  /// Rebuilds the service's own set: the union of the keep sets of its live instances; a member no live instance keeps
  /// leaves only after <paramref name="shrinkDwell"/>; the generation moves when the set does, and only the rebuild that
  /// moved it reports <see cref="ServiceKeepSet.Changed"/>.
  /// </summary>
  /// <param name="serviceName">The service.</param>
  /// <param name="shrinkDwell">The shrink dwell.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The set.</returns>
  Task<ServiceKeepSet> BuildServiceKeepSetAsync(string serviceName, TimeSpan shrinkDwell, CancellationToken cancellationToken);

  /// <summary>The service's own set as last built, with how long ago each member was kept.</summary>
  /// <param name="serviceName">The service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The members.</returns>
  Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken);

  /// <summary>
  /// Stores a peer's set when this service holds none of that kind for it, or holds an older generation; a set of the
  /// held generation only refreshes when it was heard; an older one changes nothing.
  /// </summary>
  /// <param name="entry">The entry (its <see cref="ConsumerDirectoryEntry.HeardAgo"/> is ignored: heard now).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when it was stored as new content.</returns>
  Task<bool> RecordEntryAsync(ConsumerDirectoryEntry entry, CancellationToken cancellationToken);

  /// <summary>Notes that a peer was heard with <paramref name="keepSetHash"/>: refreshes when it was heard and the
  /// protocol version agreed, and says how the hash compares with the one held.</summary>
  /// <param name="serviceName">The peer.</param>
  /// <param name="kind">A <see cref="ConsumerDirectoryKinds"/> value.</param>
  /// <param name="keepSetHash">The hash it sent.</param>
  /// <param name="protocolLevel">The protocol version agreed with it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How the hash compares.</returns>
  Task<HeldHashComparison> NoteHeardAsync(string serviceName, string kind, string keepSetHash, int protocolLevel, CancellationToken cancellationToken);

  /// <summary>Every entry held.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The entries.</returns>
  Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken);

  /// <summary>Removes every entry of a service (retirement, D3).</summary>
  /// <param name="serviceName">The service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when there was one.</returns>
  Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken);

  /// <summary>
  /// #3067: records the integrity capability <paramref name="serviceName"/> announced in its latest hello or reply
  /// (<see cref="IntegrityCapability"/>), already negotiated; the latest heard replaces the one before. Kept where the
  /// service keeps its directory, so it survives a restart and is read without waiting for another hello.
  /// </summary>
  /// <param name="serviceName">The announcing service, as it names itself.</param>
  /// <param name="level">The level, <see cref="IntegrityCapability.NONE"/> when it announced nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task RecordIntegrityLevelAsync(string serviceName, int level, CancellationToken cancellationToken);
}
