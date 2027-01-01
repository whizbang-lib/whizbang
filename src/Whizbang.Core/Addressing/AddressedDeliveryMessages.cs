// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Addressing;

/// <summary>
/// A message of addressed delivery's handshake (#2847), on <see cref="AddressedDeliveryControlTopic.NAME"/>: who sent it,
/// to whom (null for every service), and the protocol versions the sender speaks.
/// </summary>
/// <remarks>
/// Additive JSON under a pinned id: a field a newer release adds is ignored by an older one, and a missing protocol range
/// reads as version 1 to 1 (<see cref="AddressedDeliveryProtocol.Negotiate"/>). A release without addressed delivery
/// never subscribes to the topic.
/// </remarks>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
public interface IAddressedDeliveryMessage : IEvent, IControlPlaneMessage {
  /// <summary>The sending service, as its instances name it.</summary>
  string Sender { get; }

  /// <summary>The service the message is for, or null when it is for every service.</summary>
  string? Recipient { get; }

  /// <summary>The oldest protocol version the sender speaks; 0 when the sender did not say (read as 1).</summary>
  int ProtocolMin { get; }

  /// <summary>The newest protocol version the sender speaks; 0 when the sender did not say (read as 1).</summary>
  int ProtocolMax { get; }
}

/// <summary>One service's keep set on the wire: its kind, hash and generation, and the set itself.</summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
public sealed record AddressedKeepSet {
  /// <summary>A <see cref="ConsumerDirectoryKinds"/> value.</summary>
  public string Kind { get; init; } = ConsumerDirectoryKinds.CONSUMED;

  /// <summary>The set's hash (<see cref="KeepSet.Fingerprint"/>).</summary>
  public required string Hash { get; init; }

  /// <summary>The sender's generation for the set: a counter its database moves when the set changes.</summary>
  public required long Generation { get; init; }

  /// <summary>The payload types kept, wire form.</summary>
  public IReadOnlyList<string> Types { get; init; } = [];

  /// <summary>The namespaces kept whole, lowercase.</summary>
  public IReadOnlyList<string> Namespaces { get; init; } = [];

  /// <summary>False when the sender sent namespaces in place of some types, to stay under the size cap.</summary>
  public bool Complete { get; init; }
}

/// <summary>The hash a sender holds for one peer.</summary>
/// <param name="Service">The peer.</param>
/// <param name="Hash">The hash of the peer's set the sender holds.</param>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
public sealed record HeldKeepSetHash(string Service, string Hash);

/// <summary>
/// "I am here" (#2847): sent by a starting service's maintainer instance to every service, or by any service to one peer
/// to redo an exchange (the drift net). Carries the sender's hash and, per peer, the hash it holds, so each peer sends
/// its set only when the two differ.
/// </summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs</tests>
[PinnedId("6a28799e-253e-48af-9b00-24c3b9494164")]
public sealed record AddressedDeliveryHello : IAddressedDeliveryMessage {
  /// <summary>The sender's stream: one per service, the session the broker orders its messages in.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Sender { get; init; }

  /// <inheritdoc />
  public string? Recipient { get; init; }

  /// <inheritdoc />
  public int ProtocolMin { get; init; }

  /// <inheritdoc />
  public int ProtocolMax { get; init; }

  /// <summary>The sender's keep-set hash.</summary>
  public required string KeepSetHash { get; init; }

  /// <summary>The sender's generation for that set.</summary>
  public long Generation { get; init; }

  /// <summary>The hash the sender holds for each peer it knows.</summary>
  public IReadOnlyList<HeldKeepSetHash> Held { get; init; } = [];
  /// <summary>
  /// #3067: the integrity capability the sender's driver registered (<see cref="IntegrityCapability"/>); 0 from a release
  /// without the field, which reads as nothing announced.
  /// </summary>
  public int IntegrityLevel { get; init; }
}

/// <summary>
/// "We are here" (#2847): one live service's reply to a hello, or its acknowledgment of a set, addressed to the sender
/// alone. It carries its own set only when the sender holds a different hash for it.
/// </summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs</tests>
[PinnedId("0b26d18d-41a3-49d6-b6d8-2d01ab815e7a")]
public sealed record AddressedDeliveryHere : IAddressedDeliveryMessage {
  /// <summary>The sender's stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Sender { get; init; }

  /// <inheritdoc />
  public required string? Recipient { get; init; }

  /// <inheritdoc />
  public int ProtocolMin { get; init; }

  /// <inheritdoc />
  public int ProtocolMax { get; init; }

  /// <summary>The sender's keep-set hash.</summary>
  public required string KeepSetHash { get; init; }

  /// <summary>The sender's generation for that set.</summary>
  public long Generation { get; init; }

  /// <summary>The hash the sender now holds for the addressee: the acknowledgment of the addressee's set.</summary>
  public string? HeldHashOfYou { get; init; }

  /// <summary>The sender's set, when the addressee holds a different hash for it.</summary>
  public AddressedKeepSet? KeepSet { get; init; }

  /// <summary>Whether the sender needs the addressee's set (it holds a different hash, or none).</summary>
  public bool NeedsYourKeepSet { get; init; }
  /// <summary>
  /// #3067: the integrity capability the sender's driver registered (<see cref="IntegrityCapability"/>); 0 from a release
  /// without the field, which reads as nothing announced.
  /// </summary>
  public int IntegrityLevel { get; init; }
}

/// <summary>
/// A service's set (#2847): to one peer that asked for it, or to every service when it changed ("my types changed").
/// </summary>
/// <docs>messaging/addressed-delivery#the-handshake</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs</tests>
[PinnedId("edaeda67-f8af-446f-bcad-efb906627640")]
public sealed record AddressedDeliveryKeepSet : IAddressedDeliveryMessage {
  /// <summary>The sender's stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Sender { get; init; }

  /// <inheritdoc />
  public string? Recipient { get; init; }

  /// <inheritdoc />
  public int ProtocolMin { get; init; }

  /// <inheritdoc />
  public int ProtocolMax { get; init; }

  /// <summary>The set.</summary>
  public required AddressedKeepSet KeepSet { get; init; }
}

/// <summary>
/// An operator retired <see cref="ServiceName"/> (#2847, D3): every service removes its entry and confirms to the sender.
/// </summary>
/// <docs>messaging/addressed-delivery#retiring-an-entry</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs</tests>
[PinnedId("eab42269-a21f-465c-a22c-e4fba6d4e657")]
public sealed record AddressedDeliveryRetired : IAddressedDeliveryMessage {
  /// <summary>The sender's stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Sender { get; init; }

  /// <inheritdoc />
  public string? Recipient { get; init; }

  /// <inheritdoc />
  public int ProtocolMin { get; init; }

  /// <inheritdoc />
  public int ProtocolMax { get; init; }

  /// <summary>The retirement, so each confirmation names the call it answers.</summary>
  public required Guid RetirementId { get; init; }

  /// <summary>The retired service.</summary>
  public required string ServiceName { get; init; }
}

/// <summary>A service applied a retirement (#2847): sent to the service whose operator retired the entry.</summary>
/// <docs>messaging/addressed-delivery#retiring-an-entry</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs</tests>
[PinnedId("0d8ec67e-c175-4d75-ae4d-e350a2848b35")]
public sealed record AddressedDeliveryRetirementApplied : IAddressedDeliveryMessage {
  /// <summary>The sender's stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Sender { get; init; }

  /// <inheritdoc />
  public required string? Recipient { get; init; }

  /// <inheritdoc />
  public int ProtocolMin { get; init; }

  /// <inheritdoc />
  public int ProtocolMax { get; init; }

  /// <summary>The retirement applied.</summary>
  public required Guid RetirementId { get; init; }

  /// <summary>The retired service.</summary>
  public required string ServiceName { get; init; }

  /// <summary>Whether the sender held an entry it removed.</summary>
  public bool Removed { get; init; }
}
