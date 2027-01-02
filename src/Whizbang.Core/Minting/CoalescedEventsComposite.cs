// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Minting;

/// <summary>
/// The generic coalesced-batch carrier: one wire envelope bundling the pending singles a
/// coalesce-bound tag group folded (see <c>TagOptions.Coalesce</c>), expanded by the standard
/// composite fan-out at the consumer. This is the default composite a coalesce binding ships
/// with; a binding may supply its own factory instead (the built-in audit binding ships
/// <c>AuditEventsComposite</c>) — factories are code, never reflection.
/// </summary>
/// <remarks>
/// <para>
/// <b>Raw carry</b> (<see cref="IRawInnerComposite"/>): the folded singles' payloads are already
/// serialized wire JSON sitting in outbox rows — they ride verbatim with their stored wire type
/// names. No rehydration, no polymorphic re-serialization, no AOT metadata cliff (the proven
/// <see cref="RedeliveryComposite"/> idiom).
/// </para>
/// <para>
/// <b>Identity preservation</b> (<see cref="IIdentityPreservingComposite"/>): each child keeps
/// its single's ORIGINAL message id, so a single that raced its max-delay floor (shipping
/// individually) while also being folded dedups at the consumer's inbox instead of
/// double-delivering.
/// </para>
/// <para>
/// <b>Atomicity</b> follows the binding's <c>CoalescePolicyOptions.Atomicity</c>
/// (default <see cref="FanoutAtomicity.Independent"/> — coalesce groups bundle self-contained
/// records, so one poison inner dead-letters alone).
/// </para>
/// </remarks>
/// <docs>fundamentals/messages/message-tags#coalescing</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_DefaultFactory_BuildsRawCarryCompositeFromSinglesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeInboxFanoutTests.cs:TryExpand_CoalescedEventsComposite_DeliversEachInnerAsync</tests>
[PinnedId("4cdff50e-b094-4bb8-b6ef-acc86ce2469e")]
public sealed class CoalescedEventsComposite
  : CompositeEventBase, IIdentityPreservingComposite, IRawInnerComposite, IControlPlaneMessage {
  /// <summary>
  /// Each folded single's raw stored payload JSON, verbatim from its outbox row — never
  /// rehydrated (see <see cref="IRawInnerComposite"/>).
  /// </summary>
  public List<JsonElement> InnerPayloads { get; init; } = [];

  /// <summary>Each folded single's stored wire type name ("Type, Assembly"), parallel to <see cref="InnerPayloads"/>.</summary>
  public List<string> InnerTypeNames { get; init; } = [];

  /// <summary>Each folded single's ORIGINAL outbox message id, parallel to <see cref="InnerPayloads"/>.</summary>
  public List<Guid> InnerEventIds { get; init; } = [];

  /// <summary>Each folded single's ORIGINAL stream id, parallel to <see cref="InnerPayloads"/> (#596). Empty on composites minted by older builds — children then inherit the composite's stream.</summary>
  public List<Guid> InnerStreamIds { get; init; } = [];

  /// <summary>
  /// Each folded single's position in the producer's commit lane, parallel to <see cref="InnerPayloads"/> (#1628): the
  /// <c>SourceCommitSequence</c> a direct delivery of the single carries. A null entry is a single with no position
  /// (not stored as an event, not yet stamped, or forwarded from another origin). Null on a composite minted by an older
  /// build: its children then carry the composite's own sequence, as before.
  /// </summary>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoalescedChildOriginSequenceTests.cs:TryExpand_CoalescedComposite_EachChildCarriesItsOwnSinglesSequenceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoalescedChildOriginSequenceTests.cs:OlderProducersComposite_ReadsWithNoSequences_AndChildrenCarryTheCompositesAsync</tests>
  public List<long?>? InnerCommitSequences { get; init; }

  /// <summary>
  /// #2800: each folded single's stream version at the producer, parallel to <see cref="InnerPayloads"/>: the
  /// <c>SourceStreamVersion</c> a direct delivery of the single carries, present whether or not it was stamped. A null
  /// entry is a single with no version (not stored as an event, or forwarded from another origin). Null on a composite
  /// minted by an older build: its children then carry no version, as before.
  /// </summary>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoalescedChildOriginVersionTests.cs</tests>
  public List<long?>? InnerStreamVersions { get; init; }

  /// <summary>
  /// #2832: each folded single's derivation fingerprint, parallel to <see cref="InnerPayloads"/>: the fingerprint its
  /// stored envelope carries, so a child is compared like a direct delivery of its single. A null entry is a single whose
  /// id was minted. Null on a composite minted by an older build: its children then carry none and dedup as before.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoalescedChildOriginVersionTests.cs:BuildDefaultComposite_CarriesEachSinglesDerivationFingerprintInFoldOrderAsync</tests>
  public List<int?>? InnerDerivationFingerprints { get; init; }

  /// <summary>
  /// #3372: which version of which message each child's payload was written as, parallel to the payloads, with a null entry
  /// for one nobody said it of. Null when that is every child, so a bundle of messages that never changed carries nothing new,
  /// and from an older build, whose children are of unknown versions.
  /// </summary>
  /// <docs>fundamentals/events/message-contract-versions</docs>
  public List<Whizbang.Core.Observability.MessageContractStamp?>? InnerContracts { get; init; }

  IReadOnlyList<JsonElement> IRawInnerComposite.InnerPayloads => InnerPayloads;

  IReadOnlyList<string> IRawInnerComposite.InnerTypeNames => InnerTypeNames;

  IReadOnlyList<Guid> IIdentityPreservingComposite.InnerEventIds => InnerEventIds;

  IReadOnlyList<long?>? IIdentityPreservingComposite.InnerCommitSequences => InnerCommitSequences;

  IReadOnlyList<long?>? IIdentityPreservingComposite.InnerStreamVersions => InnerStreamVersions;

  IReadOnlyList<int?>? IIdentityPreservingComposite.InnerDerivationFingerprints => InnerDerivationFingerprints;

  IReadOnlyList<Whizbang.Core.Observability.MessageContractStamp?>? IIdentityPreservingComposite.InnerContracts => InnerContracts;

  IReadOnlyList<Guid>? IRawInnerComposite.InnerStreamIds => InnerStreamIds.Count > 0 ? InnerStreamIds : null;
}
