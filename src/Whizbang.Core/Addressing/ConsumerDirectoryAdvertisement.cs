// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Addressing;

/// <summary>
/// One service's consumer-directory entry, published on the control topic (#2847): what the service keeps at its
/// receive boundary, as the union of its live instances, with a generation that moves whenever the set does. Every
/// service stores the newest generation it hears in its own database and addresses what it publishes by it.
/// </summary>
/// <remarks>
/// <para>
/// Additive JSON under a pinned id: a field a newer release adds is ignored by an older one, and a field an older
/// release omits reads as its safe value (<see cref="ProtocolLevel"/> 0, <see cref="Complete"/> false,
/// <see cref="Applied"/> empty). A release without addressed delivery discards the message on receipt.
/// </para>
/// <para>
/// Control-class traffic: its lifetime is a few advertisement intervals and losing it costs nothing, because the next
/// window resends the whole entry.
/// </para>
/// </remarks>
/// <docs>messaging/addressed-delivery#the-advertisement</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Addressing/ConsumerDirectoryWorkerTests.cs</tests>
[PinnedId("8d2c4f61-3a97-4b0e-9e15-6c7a2d4b8f30")]
public sealed record ConsumerDirectoryAdvertisement : IEvent, IControlPlaneMessage {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The protocol level this release advertises: 1, it stamps what it publishes.</summary>
  public const int PROTOCOL_LEVEL = 1;
#pragma warning restore CA1707

  private static readonly Guid _streamNamespace = Guid.Parse("4b7e1d09-6f2a-4c83-a5d1-0e9f3b62c714");

  /// <summary>The advertising service's own stream: one per service, the session the broker orders its entries in.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The advertising service.</summary>
  public required string ServiceName { get; init; }

  /// <summary>Moves whenever <see cref="Types"/>, <see cref="Namespaces"/> or <see cref="AddressedTopics"/> change: a
  /// counter, never a timestamp. A receiver ignores a generation it already holds or has passed.</summary>
  public required long Generation { get; init; }

  /// <summary>The lowest protocol level among the service's live instances: 0 means one of them cannot stamp.</summary>
  public int ProtocolLevel { get; init; }

  /// <summary>The topics on which the service's subscription filters by address. Empty until Addressed mode is
  /// available.</summary>
  public IReadOnlyList<string> AddressedTopics { get; init; } = [];

  /// <summary>The payload types the service keeps, wire form.</summary>
  public IReadOnlyList<string> Types { get; init; } = [];

  /// <summary>The namespaces the service keeps whole, lowercase.</summary>
  public IReadOnlyList<string> Namespaces { get; init; } = [];

  /// <summary>For every entry the advertiser holds, the generation it has applied: the acknowledgment a consumer
  /// waits for before it removes a bridge rule.</summary>
  public IReadOnlyList<ConsumerDirectoryAck> Applied { get; init; } = [];

  /// <summary>False when the advertiser replaced some types with their namespaces to stay under the size cap.</summary>
  public bool Complete { get; init; }

  /// <summary>The stream a service's advertisements are published on.</summary>
  /// <param name="serviceName">The service.</param>
  /// <returns>Its stream id.</returns>
  public static Guid StreamFor(string serviceName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    return NameBasedGuid.V5(_streamNamespace, serviceName.ToLowerInvariant());
  }
}

/// <summary>An advertiser's acknowledgment that it applied <paramref name="Generation"/> of <paramref name="Service"/>'s entry.</summary>
/// <param name="Service">The service whose entry was applied.</param>
/// <param name="Generation">The generation applied.</param>
/// <docs>messaging/addressed-delivery#the-advertisement</docs>
public sealed record ConsumerDirectoryAck(string Service, long Generation);

/// <summary>One service's entry as this service holds it.</summary>
/// <param name="ServiceName">The service.</param>
/// <param name="Generation">The newest generation heard.</param>
/// <param name="ProtocolLevel">Its protocol level.</param>
/// <param name="Types">The types it keeps.</param>
/// <param name="Namespaces">The namespaces it keeps whole.</param>
/// <param name="AddressedTopics">The topics it filters by address on.</param>
/// <param name="Applied">Its acknowledgments.</param>
/// <param name="Complete">Whether its type list is complete.</param>
/// <param name="HeardAgo">How long ago, by this service's store clock, it was last heard.</param>
/// <docs>messaging/addressed-delivery#the-directory</docs>
public sealed record ConsumerDirectoryEntry(
  string ServiceName,
  long Generation,
  int ProtocolLevel,
  IReadOnlyList<string> Types,
  IReadOnlyList<string> Namespaces,
  IReadOnlyList<string> AddressedTopics,
  IReadOnlyList<ConsumerDirectoryAck> Applied,
  bool Complete,
  TimeSpan HeardAgo);

/// <summary>What one instance keeps, as it registers it.</summary>
/// <param name="InstanceId">The instance.</param>
/// <param name="ServiceName">Its service.</param>
/// <param name="KeepSet">What it keeps.</param>
/// <param name="ProtocolLevel">Its protocol level.</param>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
public sealed record InstanceKeepSet(Guid InstanceId, string ServiceName, KeepSet KeepSet, int ProtocolLevel);

/// <summary>A service's entry as the window's winner built it: the union of its live instances, after the dwell.</summary>
/// <param name="ServiceName">The service.</param>
/// <param name="Generation">The entry's generation.</param>
/// <param name="ProtocolLevel">The lowest level among its live instances.</param>
/// <param name="KeepSet">What the service keeps.</param>
/// <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
public sealed record ServiceKeepSetEntry(string ServiceName, long Generation, int ProtocolLevel, KeepSet KeepSet);

/// <summary>One member of a service's fleet keep set, with how long ago a live instance last kept it (#2060 reads this
/// to decide what no live instance has kept for its own dwell).</summary>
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

/// <summary>
/// Where a service keeps the consumer directory (#2847, D4): its instances' keep sets, its own advertised entry and its
/// dwell, and the entries it heard from every service. The default holds them in process; a database driver replaces it
/// with tables in the service's own database.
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
  /// Claims this window's advertisement for the service and builds its entry: the union of the keep sets of its live
  /// instances; a member no live instance keeps leaves only after <paramref name="shrinkDwell"/>; the generation moves
  /// when the set does. Null when the window is already claimed (within <paramref name="interval"/>) and
  /// <paramref name="force"/> is false.
  /// </summary>
  /// <param name="serviceName">The service.</param>
  /// <param name="interval">The advertisement interval.</param>
  /// <param name="shrinkDwell">The shrink dwell.</param>
  /// <param name="force">Claim even inside the interval (a change to advertise now).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The entry, or null.</returns>
  Task<ServiceKeepSetEntry?> ClaimAdvertisementAsync(
    string serviceName, TimeSpan interval, TimeSpan shrinkDwell, bool force, CancellationToken cancellationToken);

  /// <summary>The service's fleet keep set as last built, with how long ago each member was kept.</summary>
  /// <param name="serviceName">The service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The members.</returns>
  Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken);

  /// <summary>Stores a heard advertisement when its generation is newer than the one held; a repeat of the held
  /// generation only refreshes when it was heard; an older one changes nothing.</summary>
  /// <param name="advertisement">The advertisement.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when it was stored as the newest generation.</returns>
  Task<bool> RecordAdvertisementAsync(ConsumerDirectoryAdvertisement advertisement, CancellationToken cancellationToken);

  /// <summary>Every entry held.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The entries.</returns>
  Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken);

  /// <summary>Removes a service's entry (operator retirement, D3).</summary>
  /// <param name="serviceName">The service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when there was one.</returns>
  Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken);

  /// <summary>Removes every entry not heard for <paramref name="silentFor"/> (automatic retirement, off by default).</summary>
  /// <param name="silentFor">The silence that retires an entry.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The retired services.</returns>
  Task<IReadOnlyList<string>> RetireSilentAsync(TimeSpan silentFor, CancellationToken cancellationToken);
}
