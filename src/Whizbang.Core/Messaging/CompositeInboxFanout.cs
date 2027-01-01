// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Validation;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Dispatch-time fan-out of a composite event into N child inbox messages. A composite arrives as an
/// ordinary inbox row; at the dispatch seam (<c>InboxDispatchWorker</c>) it is expanded here into one
/// inbox message per inner event, which the handler-commit path stores while deleting the composite
/// row — so the composite is never written to the event store, only its children are.
/// </summary>
/// <remarks>
/// <para>
/// AOT-clean by construction: each child is built as a concrete <see cref="MessageEnvelope{T}"/> of
/// <see cref="IMessage"/> and serialized through <see cref="IEnvelopeSerializer.SerializeEnvelope{TMessage}"/>,
/// which derives the wire type from the payload's <em>runtime</em> type (not the generic parameter).
/// That sidesteps both reflective hops the legacy transport-edge expander used
/// (<c>Activator.CreateInstance</c> + <c>MakeGenericMethod</c>) — no runtime reflection on this path.
/// </para>
/// <para>
/// Children inherit the composite's identity context (Hops by reference, source-service stamps,
/// dispatch context) so receiver-side per-source cursor logic treats fan-out exactly like ordinary
/// delivery. Each child gets a fresh <see cref="MessageId"/> so inbox dedup keeps them distinct.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/composite-events#dispatch-fanout</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeInboxFanoutTests.cs</tests>
public static partial class CompositeInboxFanout {
  private const string LOG_CATEGORY = "Whizbang.Core.Messaging.CompositeInboxFanout";

  /// <summary>
  /// True when <paramref name="wireTypeName"/> names a type the compile-time catalog stamps as a
  /// composite. The receive-side "no local consumer" gates MUST consult this before dropping:
  /// a composite is wire-only (an <c>IMessage</c>, never an <c>IEvent</c>), so nothing registers a
  /// consumer for the composite type <em>itself</em> — its consumers are registered against the
  /// INNER event types, which only become addressable once <see cref="TryExpand"/> runs at the
  /// dispatch seam. Without the exemption <c>HasAnyConsumer</c> is false for every composite by
  /// construction and the gate drops it before any inbox row is written, losing the whole bundle
  /// with no dead-letter and no recovery path — and the drop logs at <c>Debug</c>, so it is silent
  /// wherever verbose logging is off. Same shape as the body-offload claim exemption in
  /// <see cref="EnvelopeTypeNameHelper.IsBodyClaimEnvelope"/>.
  /// </summary>
  /// <param name="wireTypeName">
  /// The inner payload's assembly-qualified wire name, as produced by
  /// <see cref="EnvelopeTypeNameHelper.ExtractInnerTypeName"/>. Reduced here to the catalog's
  /// no-assembly <c>Ns.Outer+Nested</c> form.
  /// </param>
  /// <param name="markerResolver">
  /// The catalog-backed marker lookup, or <c>null</c> when the host wired none — a null resolver
  /// yields <c>false</c> so callers keep their pre-existing behavior rather than guessing.
  /// </param>
  /// <remarks>
  /// Name-based by necessity: the payload is still an undeserialized <c>JsonElement</c> at the
  /// receive boundary, so a runtime <c>payload is ICompositeEvent</c> check is blind there — the
  /// same rationale that makes <see cref="IEventMarkerResolver"/> load-bearing for
  /// <see cref="EventFlags"/> derivation. A catalog miss means "unknown here", not "composite".
  /// </remarks>
  /// <docs>fundamentals/messaging/composite-events#dispatch-fanout</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeInboxFanoutTests.cs:IsCompositeWireType_CatalogStampsComposite_ReturnsTrueAsync</tests>
  public static bool IsCompositeWireType(string? wireTypeName, IEventMarkerResolver? markerResolver) {
    if (markerResolver is null || EventFlagsDeriver.ToClrTypeName(wireTypeName) is not { } clrTypeName) {
      return false;
    }
    return markerResolver.Resolve(clrTypeName) is { } flags && flags.HasFlag(EventFlags.Composite);
  }

  /// <summary>The disposition of a fan-out attempt.</summary>
  public enum FanoutOutcome {
    /// <summary>The envelope payload is not an <see cref="ICompositeEvent"/> — caller proceeds normally.</summary>
    NotComposite,
    /// <summary>Expanded successfully; <see cref="FanoutResult.Children"/> holds the child inbox messages.</summary>
    Expanded,
    /// <summary>Inner-event count exceeded the composite's cap — caller routes to the DLQ.</summary>
    CapExceeded,
    /// <summary>Expansion or child serialization failed — caller routes to the DLQ.</summary>
    Failed,
    /// <summary>
    /// No local type that represents a child can hold it (#3374). It is this build's gap, so the caller routes the composite
    /// to the DLQ with the reason a later build gets it back for.
    /// </summary>
    Refused,
  }

  /// <summary>Outcome of <see cref="TryExpand"/>.</summary>
  /// <param name="Outcome">What happened.</param>
  /// <param name="Children">Child inbox messages (empty unless <see cref="FanoutOutcome.Expanded"/>).</param>
  /// <param name="Detail">Human-readable failure detail for DLQ error text (null on success).</param>
  /// <param name="CompositeTypeName">Full name of the composite type (null when not a composite).</param>
  /// <param name="UnsubscribedChildren">Children dropped at expansion because the consumer has no subscription for their type (#736).</param>
  /// <param name="ReattributedChildren">Children of a redelivery bundle stored under their type's true owner instead of
  /// the origin the bundle names, which does not own it (#2116).</param>
  public readonly record struct FanoutResult(
    FanoutOutcome Outcome,
    IReadOnlyList<InboxMessage> Children,
    string? Detail,
    string? CompositeTypeName,
    int UnsubscribedChildren = 0,
    int ReattributedChildren = 0);

  /// <summary>
  /// Expands <paramref name="composite"/> into child inbox messages, inheriting identity context from
  /// <paramref name="source"/> (the original inbox envelope) and serializing each child via the
  /// scope-resolved <see cref="IEnvelopeSerializer"/>. Never throws for composite-shaped failures —
  /// cap/expansion problems are returned as <see cref="FanoutOutcome.CapExceeded"/> /
  /// <see cref="FanoutOutcome.Failed"/> so the caller can dead-letter the composite row.
  /// Under <see cref="FanoutAtomicity.Independent"/>, a dropped inner event is logged (first-drop
  /// detail + count summary) so a partially-lost fan-out is diagnosable rather than silent.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeInboxFanoutTests.cs:TryExpand_NullInner_Independent_LogsTheDroppedChildAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeUnresolvedInnerMessageTests.cs:TryExpand_AtomicCompositeWithUnresolvedInner_ExpandsResolvableChildrenAsync</tests>
  /// <param name="composite">The composite payload, or null when the row is not a composite.</param>
  /// <param name="source">The composite's own inbox envelope.</param>
  /// <param name="scope">The dispatch scope (serializer, catalog, resolvers, logging).</param>
  /// <param name="replacementInner">A pre-fanout directive's replacement for the inner events.</param>
  /// <param name="hasConsumer">Answers whether this consumer subscribes to a child type (by wire type name); a child it does not subscribe to is dropped at expansion and counted (#736). Null keeps every child.</param>
  /// <param name="ownerOf">For a redelivery bundle: a child type's true owner when the origin the bundle names does not own
  /// it (<see cref="MisattributedOrigin.ForBundle"/>), or null when the bundle's origin stands. Such a child is stored
  /// under the owner with no origin sequence, and counted (#2116). Null keeps every child's origin.</param>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamResolutionParityTests.cs:StoredStream_IsTheStreamTheProducerStoredItOnAsync</tests>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Expanding a composite checks five things that can disagree (the inner count against the cap, against the carried ids, against the carried sequences, each inner against null, and each child against the consumer's subscriptions) and every disagreement has a different outcome under Atomic than under Independent. The branching is the atomicity contract, and the two modes have to be read together to see that a drop is logged exactly once.")]
  public static FanoutResult TryExpand(
      ICompositeEvent? composite,
      IMessageEnvelope source,
      IServiceProvider scope,
      IEnumerable<IMessage>? replacementInner = null,
      Func<string, bool>? hasConsumer = null,
      Func<Guid, string, Guid?>? ownerOf = null) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(scope);

    if (composite is null) {
      return new FanoutResult(FanoutOutcome.NotComposite, [], null, null);
    }

    var compositeTypeName = TypeNameFormatter.DisplayName(composite.GetType());
    var serializer = scope.GetService<IEnvelopeSerializer>()
      ?? throw new InvalidOperationException("IEnvelopeSerializer is required for composite fan-out but is not registered.");
    var eventTypeProvider = scope.GetService<IEventTypeProvider>();
    // Inner events are typed objects here, so the typed fallback in EventFlagsDeriver covers marker
    // interfaces even without the resolvers; the catalog-backed resolvers add [Ephemeral]-attributed
    // (non-marker) types. Both optional — fan-out never fails for lack of them.
    var eventMarkerResolver = scope.GetService<IEventMarkerResolver>();
    var ephemeralModeResolver = scope.GetService<IEphemeralModeResolver>();
    // Reads the stream each typed child's payload names, the one its producer stored it on (#1798).
    var streamIdExtractor = scope.GetService<IStreamIdExtractor>();
    // Null-object default so a dropped inner event is ALWAYS logged (NullLogger no-ops only when the
    // host has no logging configured).
    var logger = scope.GetLoggerOrNullLogger(LOG_CATEGORY);

    // Raw-inner composites (re-delivery bundles) carry children as stored wire JSON + type names —
    // no typed payloads exist on either side, so they expand through the raw path. A replacement
    // set (pre-fanout directive) is typed and takes the typed path as before.
    if (replacementInner is null && composite is IRawInnerComposite rawComposite) {
      return _expandRaw(rawComposite, compositeTypeName, source, eventMarkerResolver, ephemeralModeResolver, streamIdExtractor, hasConsumer, ownerOf,
        scope.GetService<JsonSerializerOptions>());
    }

    // A pre-fanout directive may replace the composite's own inner events (filter / transform / re-key).
    var inners = replacementInner ?? composite.InnerEvents;
    var atomic = composite.Atomicity == FanoutAtomicity.Atomic;
    var max = composite.MaxInnerEventsAllowed;
    // Shared composite-lineage hop chain for every child: a creation hop pointing back to the composite
    // (CausationId = composite MessageId, CausationType = composite type) so "these events came from
    // composite X" is queryable, followed by the composite's own journey. Built once and shared by
    // reference across all children — same causation for the whole batch, no per-child allocation.
    var childHops = _buildLineageHops(composite, source);
    // Identity-preserving composites (re-delivery bundles) carry the children's ORIGINAL message
    // ids parallel to the inner events. STRICT pairing: any desync (count mismatch, null inner)
    // fails the whole expansion — these bundles are machine-built, so a mismatch is a producer
    // bug and guessing at the pairing would re-mint identities that consumers dedup on.
    var identityComposite = composite as IIdentityPreservingComposite;
    var identityIds = identityComposite?.InnerEventIds;
    // Phase B: original ORIGIN identity — windowed integrity accounting keys on (origin service,
    // origin commit sequence), so repaired children must recount inside their original window.
    var identitySequences = identityComposite?.InnerCommitSequences;
    var originOverride = identityComposite?.OriginServiceId ?? Guid.Empty;
    // #3216: an ordinary composite's envelope carries each child's origin position by ordinal.
    var (carriedSequences, carriedVersions) = _carriedPositions(identityComposite, source);
    // #3389: each child as its sender wrote it. A directive's replacement set was never sent.
    var sentInners = replacementInner is null ? _sentInners(composite, source) : null;
    var children = new List<InboxMessage>();
    var count = 0;
    var droppedCount = 0;
    var unsubscribed = 0;
    var unresolved = 0;

    foreach (var readInner in inners) {
      var inner = readInner;
      count++;
      if (identityIds is not null && count > identityIds.Count) {
        return new FanoutResult(
          FanoutOutcome.Failed, [],
          $"Identity-preserving composite '{compositeTypeName}' yielded more inner events than InnerEventIds ({identityIds.Count}).",
          compositeTypeName);
      }
      if (identitySequences is not null && count > identitySequences.Count) {
        return new FanoutResult(
          FanoutOutcome.Failed, [],
          $"Identity-preserving composite '{compositeTypeName}' yielded more inner events than InnerCommitSequences ({identitySequences.Count}).",
          compositeTypeName);
      }
      if (count > max) {
        // Cap breach is a producer bug (runaway enumerator), not a per-child fault — whole composite
        // dead-letters regardless of atomicity; stop at the first yield past the cap.
        return new FanoutResult(
          FanoutOutcome.CapExceeded, [],
          $"Composite '{compositeTypeName}' yielded at least {count} inner events, exceeding MaxInnerEventsAllowed ({max}).",
          compositeTypeName);
      }
      if (inner is null) {
        if (identityIds is not null) {
          return new FanoutResult(
            FanoutOutcome.Failed, [],
            $"Identity-preserving composite '{compositeTypeName}' yielded a null inner event at position {count - 1} — the id pairing cannot be preserved.",
            compositeTypeName);
        }
        if (atomic) {
          return new FanoutResult(
            FanoutOutcome.Failed, [],
            $"Composite '{compositeTypeName}' yielded a null inner event at position {count - 1}.",
            compositeTypeName);
        }
        // Independent: drop the bad child, keep the batch — but never silently. Log the first drop
        // in full and summarize the rest, so a partially-lost fan-out is diagnosable rather than
        // reported as a clean Expanded.
        if (droppedCount == 0) {
          LogNullInnerDropped(logger, compositeTypeName, count - 1);
        }
        droppedCount++;
        continue;
      }
      // An inner event named by the name its type had before a rename, or by one only a local type represents, reads as
      // unresolved, because the composite's JSON is read by current names only. It is this service's event all the same.
      string? sentTypeName = null;
      if (inner is UnresolvedMessage && _otherStoredName(sentInners?[count - 1]) is { } storedName) {
        sentTypeName = storedName;
      } else if (inner is UnresolvedMessage) {
        // An inner event whose type this service could not resolve when it read the composite (#915).
        // A type this service cannot name is one no consumer here can handle, so it is an unsubscribed
        // child, not a failed one — under Atomic too, or every composite mixing in event types this
        // consumer does not reference would dead-letter. Counted, and logged once per composite below.
        unresolved++;
        continue;
      }
      try {
        if (sentTypeName is not null) {
          inner = _readSent(sentInners![count - 1], sentTypeName, source, serializer);
        }
        // The ordinal is the child's position in the composite as the producer packed it (count - 1), never
        // its position in the kept set, so two consumers of one composite derive the same id for one child
        // whatever each of them drops.
        var child = _buildChildInbox(
          inner, sentInners?[count - 1], sentTypeName, composite, source, childHops, identityIds?[count - 1], count - 1, originOverride,
          identitySequences?[count - 1] ?? _carried(carriedSequences, count - 1), _carried(carriedVersions, count - 1),
          serializer, eventTypeProvider, eventMarkerResolver, ephemeralModeResolver, streamIdExtractor);
        if (hasConsumer is not null && !hasConsumer(child.MessageType)) {
          // A child nobody here subscribes to would be stored, leased, fetched and then discarded at
          // dispatch; dropping it at expansion costs nothing and is counted (#736).
          unsubscribed++;
          continue;
        }
        children.Add(child);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        if (ex is MessageRepresentationRefusedException) {
          // Dropped, the child would be lost for good, so the composite is kept for a build that can read it, whatever its
          // atomicity.
          return new FanoutResult(FanoutOutcome.Refused, [], $"Composite '{compositeTypeName}': {ex.Message}", compositeTypeName);
        }
        if (atomic) {
          return new FanoutResult(
            FanoutOutcome.Failed, [],
            $"Composite '{compositeTypeName}' child serialization failed: {ex.Message}",
            compositeTypeName);
        }
        // Independent: one bad child doesn't sink the batch — drop it and continue, but log it.
        if (droppedCount == 0) {
          LogInnerSerializeDropped(logger, ex, compositeTypeName);
        }
        droppedCount++;
      }
    }

    if (droppedCount > 0) {
      LogDroppedSummary(logger, compositeTypeName, droppedCount);
    }
    if (unresolved > 0) {
      LogUnresolvedInnerSkipped(logger, compositeTypeName, unresolved);
    }

    if (identityIds is not null && identityIds.Count != count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Identity-preserving composite '{compositeTypeName}' carries {identityIds.Count} InnerEventIds for {count} inner events.",
        compositeTypeName);
    }
    if (identitySequences is not null && identitySequences.Count != count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Identity-preserving composite '{compositeTypeName}' carries {identitySequences.Count} InnerCommitSequences for {count} inner events.",
        compositeTypeName);
    }

    return new FanoutResult(FanoutOutcome.Expanded, children, null, compositeTypeName, unsubscribed + unresolved);
  }

  /// <summary>
  /// Expands a raw-inner composite: children are built DIRECTLY from the carried stored JSON and
  /// wire type names — no typed payloads, no serializer, no polymorphic metadata anywhere on the
  /// path (the child envelope <c>MessageEnvelope&lt;JsonElement&gt;</c> IS the inbox storage form).
  /// Guards mirror the typed identity-preserving path: raw bundles are machine-built, so any
  /// count desync between payloads, type names, ids, or sequences fails the whole expansion.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The raw path re-checks every guard the typed path checks, because a raw bundle is machine-built and any count desync between payloads, type names, ids and sequences fails the whole expansion. The guards sit in one place so the two paths can be compared line by line.")]
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The raw path takes exactly what the typed path takes: the composite, its name, the source envelope, the three resolvers, the two routing questions (who consumes a type, who owns it) and the options a superseding child's key is read with. Grouping them would hide which resolver each guard uses.")]
  private static FanoutResult _expandRaw(
      IRawInnerComposite composite,
      string compositeTypeName,
      IMessageEnvelope source,
      IEventMarkerResolver? eventMarkerResolver,
      IEphemeralModeResolver? ephemeralModeResolver,
      IStreamIdExtractor? streamIdExtractor,
      Func<string, bool>? hasConsumer,
      Func<Guid, string, Guid?>? ownerOf,
      JsonSerializerOptions? jsonOptions) {
    var payloads = composite.InnerPayloads;
    var typeNames = composite.InnerTypeNames;
    var identityComposite = composite as IIdentityPreservingComposite;
    var identityIds = identityComposite?.InnerEventIds;
    var identitySequences = identityComposite?.InnerCommitSequences;
    // #2800: each child's stream version at the producer, carried beside its sequence.
    var identityVersions = identityComposite?.InnerStreamVersions;
    // #2832: and the fingerprint each child's id was derived with, so a carried id is compared like a direct delivery.
    var identityFingerprints = identityComposite?.InnerDerivationFingerprints;
    // #3372: and the version each child's payload was written as.
    var identityContracts = identityComposite?.InnerContracts;
    var originOverride = identityComposite?.OriginServiceId ?? Guid.Empty;
    // #3216: an ordinary composite's envelope carries each child's origin position by ordinal.
    var (carriedSequences, carriedVersions) = _carriedPositions(identityComposite, source);
    var isRedelivery = composite is RedeliveryComposite;
    // #2867: a bundle its writer answered stores each child with the writer's claim, which the origin correction counts.
    var claim = composite is RedeliveryComposite { AnsweredByWriter: true } ? EventFlags.AnsweredByWriter : EventFlags.None;

    if (typeNames.Count != payloads.Count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Raw composite '{compositeTypeName}' carries {typeNames.Count} InnerTypeNames for {payloads.Count} InnerPayloads.",
        compositeTypeName);
    }
    if (identityIds is not null && identityIds.Count != payloads.Count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Identity-preserving composite '{compositeTypeName}' carries {identityIds.Count} InnerEventIds for {payloads.Count} inner events.",
        compositeTypeName);
    }
    if (identitySequences is not null && identitySequences.Count != payloads.Count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Identity-preserving composite '{compositeTypeName}' carries {identitySequences.Count} InnerCommitSequences for {payloads.Count} inner events.",
        compositeTypeName);
    }
    if (identityVersions is not null && identityVersions.Count != payloads.Count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Identity-preserving composite '{compositeTypeName}' carries {identityVersions.Count} InnerStreamVersions for {payloads.Count} inner events.",
        compositeTypeName);
    }
    if (identityFingerprints is not null && identityFingerprints.Count != payloads.Count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Identity-preserving composite '{compositeTypeName}' carries {identityFingerprints.Count} InnerDerivationFingerprints for {payloads.Count} inner events.",
        compositeTypeName);
    }
    if (identityContracts is not null && identityContracts.Count != payloads.Count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Identity-preserving composite '{compositeTypeName}' carries {identityContracts.Count} InnerContracts for {payloads.Count} inner events.",
        compositeTypeName);
    }
    if (payloads.Count > composite.MaxInnerEventsAllowed) {
      return new FanoutResult(
        FanoutOutcome.CapExceeded, [],
        $"Composite '{compositeTypeName}' carries {payloads.Count} inner events, exceeding MaxInnerEventsAllowed ({composite.MaxInnerEventsAllowed}).",
        compositeTypeName);
    }

    var childHops = _buildLineageHops(composite, source);
    // #596: when the producer recorded each child's own stream, restore it; otherwise the composite's own stream
    // (#1798). Machine-built parallel lists: a count desync is a producer bug.
    var innerStreams = composite.InnerStreamIds;
    if (innerStreams is { Count: > 0 } && innerStreams.Count != payloads.Count) {
      return new FanoutResult(
        FanoutOutcome.Failed, [],
        $"Raw composite '{compositeTypeName}' carries {innerStreams.Count} inner stream ids for {payloads.Count} payloads — the pairing cannot be preserved.",
        compositeTypeName);
    }
    var children = new List<InboxMessage>(payloads.Count);
    var unsubscribed = 0;
    var reattributed = 0;
    for (var i = 0; i < payloads.Count; i++) {
      var wireTypeName = typeNames[i];
      if (payloads[i].ValueKind == JsonValueKind.Undefined || string.IsNullOrWhiteSpace(wireTypeName)) {
        return new FanoutResult(
          FanoutOutcome.Failed, [],
          $"Raw composite '{compositeTypeName}' carries an empty payload or type name at position {i} — the pairing cannot be preserved.",
          compositeTypeName);
      }
      // #3375: the service that answers can have renamed the event since. Learned before anything asks by name.
      var contract = identityContracts?[i];
      LearnedMessageNames.Registered.Learn(wireTypeName, contract);
      if (LearnedMessageNames.IsAnothersName(wireTypeName, contract)) {
        return new FanoutResult(
          FanoutOutcome.Refused, [], $"Composite '{compositeTypeName}', event {i}: {LearnedMessageNames.RefusalOf(wireTypeName, contract!)}", compositeTypeName);
      }
      if (hasConsumer is not null && !hasConsumer(wireTypeName)) {
        unsubscribed++;   // dropped before any allocation; the ordinal (i) stays the producer's position
        continue;
      }

      var sourceServiceId = originOverride != Guid.Empty ? originOverride : source.SourceServiceId;
      var sourceCommitSequence = identitySequences?[i] ?? _carried(carriedSequences, i) ?? source.SourceCommitSequence;
      var sourceStreamVersion = identityVersions?[i] ?? _carried(carriedVersions, i);
      // A bundle that carries its children's original ids keeps them; otherwise the id is derived from
      // the composite, the ordinal and the wire type, so a repeated expansion is a repeat at the key. #2832: a derived
      // child carries the fingerprint of that derivation; a carried id carries the one its composite carries for it, or none.
      int? childFingerprint;
      Guid childId;
      if (identityIds is not null) {
        childId = identityIds[i];
        childFingerprint = identityFingerprints?[i];
      } else {
        childId = CompositeChildIdentity.ForChild(source.MessageId.Value, i, wireTypeName, out var derivedFingerprint);
        childFingerprint = derivedFingerprint;
      }
      // #2116: the bundle names the service that answered it. A child of a type another service owns was only received
      // there, so it is stored under its owner; the carried sequence is a position in the answerer's lane, so none is
      // stored (zero), and the owner's next redelivery fills it.
      if (ownerOf?.Invoke(childId, wireTypeName) is { } owner) {
        sourceServiceId = owner;
        sourceCommitSequence = 0;
        sourceStreamVersion = null;   // #2800: a version in the answerer's stream, which the owner's does not number
        reattributed++;
      }
      var childEnvelope = new MessageEnvelope<JsonElement> {
        Version = source.Version,
        DispatchContext = source.DispatchContext,
        MessageId = new MessageId(childId),
        DerivationFingerprint = childFingerprint,
        Payload = payloads[i],
        Contract = contract,   // #3372: its own or unknown, and never the composite's
        Hops = childHops,
        SourceServiceId = sourceServiceId,
        SourceCommitSequence = sourceCommitSequence,
        SourceStreamVersion = sourceStreamVersion,
        CausedByServiceId = source.CausedByServiceId,
        CausedByCommitSequence = source.CausedByCommitSequence,
        StateOnly = source.StateOnly,
        Priority = source.Priority,   // a fan-out never re-decides the number: every child carries the composite's
        Flags = EventFlags.NoRebroadcast,
      };

      // Raw children come from an origin's EVENT store: a type this consumer's catalog does not list is
      // still an event. A catalog miss once demoted such children to commands, which put them in the
      // command lane ahead of real commands and then discarded them at dispatch (#736).
      const bool isEvent = true;
      var childStreamId = StreamIdentity.OfFanoutChild(
        innerStreams is { Count: > 0 } ? innerStreams[i] : null, payload: null, composite, source, streamIdExtractor);
      if (isEvent) {
        StreamIdGuard.ThrowIfEmpty(childStreamId, childEnvelope.MessageId.Value, "InboxDispatch.CompositeFanout", wireTypeName);
      }

      children.Add(new InboxMessage {
        MessageId = childEnvelope.MessageId.Value,
        HandlerName = TypeNameFormatter.GetSimpleName(wireTypeName) + "Handler",
        Priority = source.Priority,
        Envelope = childEnvelope,
        EnvelopeType = EnvelopeTypeNameHelper.Format(wireTypeName),
        StreamId = childStreamId,
        IsEvent = isEvent,
        // Name-first flag derivation — there is no typed payload to fall back to, which is exactly
        // why the catalog stamp (by wire name) is load-bearing here.
        Flags = EventFlagsDeriver.Derive(payload: null, wireTypeName, eventMarkerResolver, ephemeralModeResolver)
              | EventFlags.NoRebroadcast | claim,
        Scope = source.GetCurrentPerspectiveScope(),
        Metadata = new EnvelopeMetadata {
          MessageId = childEnvelope.MessageId,
          Hops = childEnvelope.Hops,
          DispatchContext = childEnvelope.DispatchContext,
          // #2350: a superseding child keeps the key and group its origin stored it with, read from the carried payload
          // as the live receive path reads it (ReceivedInboxMessageBuilder). Without them a restored older copy was
          // stored unkeyed, never reaped again, and the newest of its key by version.
          SupersedingKey = Lifecycle.SupersedingEvents.KeyOf(payloads[i], wireTypeName, jsonOptions),
          SupersedingGroup = Lifecycle.SupersedingEvents.GroupOf(payloads[i], wireTypeName),
          // #2850: and the subjects of a protected child.
          SubjectIds = DataProtection.ProtectedTypes.SubjectIdsOf(payloads[i], wireTypeName),
          Contract = childEnvelope.Contract,
        },
        MessageType = wireTypeName,
        SourceServiceId = sourceServiceId,
        SourceCommitSequence = sourceCommitSequence,
        SourceStreamVersion = sourceStreamVersion,
        // A redelivery restores what the event store lost, so the store checks deduplication against the event
        // store for its children instead of trusting it alone (#1843).
        RestoreIfMissing = isRedelivery,
      });
    }

    return new FanoutResult(FanoutOutcome.Expanded, children, null, compositeTypeName, unsubscribed, reattributed);
  }

  /// <summary>
  /// The composite's children as its sender wrote them, by ordinal, or <see langword="null"/> when the source envelope
  /// does not hold them: a composite expanded where it was made, or one whose children are not the
  /// <see cref="CompositeEventBase.Inner"/> list its JSON carries.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerUnstorableMessageTests.cs:Composite_ChildWithAFieldThisBuildDoesNotHave_KeepsItThroughFanoutAsync</tests>
  private static List<JsonElement>? _sentInners(ICompositeEvent composite, IMessageEnvelope source) =>
    composite is CompositeEventBase typed
      && source is IMessageEnvelope<JsonElement> { Payload: { ValueKind: JsonValueKind.Object } payload }
      && payload.TryGetProperty(nameof(CompositeEventBase.Inner), out var inner)
      && inner.ValueKind == JsonValueKind.Array
      && inner.GetArrayLength() == typed.Inner.Count
        ? [.. inner.EnumerateArray()]
        : null;

  /// <summary>
  /// The former stored name the child's discriminator stands for, or the name of the message a local type represents, or
  /// null. A child that names a type's current name and
  /// still read as unresolved is one this build set aside (a type whose metadata cannot be built), and stays that way.
  /// </summary>
  private static string? _otherStoredName(JsonElement? sentInner) {
    if (sentInner is not { ValueKind: JsonValueKind.Object } sent
        || !sent.TryGetProperty("$type"u8, out var member)
        || member.ValueKind != JsonValueKind.String) {
      return null;
    }
    var discriminator = member.GetString()!;
    if (StoredTypeResolver.TryGetStoredName(discriminator, out var storedName)) {
      return StoredTypeResolver.TryGetCurrentName(storedName, out _) ? storedName : null;
    }
    // A discriminator names no assembly, and separates a nested type with a dot.
    return MessageRepresentations.Registered.GetAll()
      .FirstOrDefault(r => string.Equals(r.FullName.Replace('+', '.'), discriminator, StringComparison.Ordinal))?.Message;
  }

  /// <summary>The child its sender wrote, read as the type its name stands for.</summary>
  private static IMessage _readSent(JsonElement sentInner, string storedName, IMessageEnvelope source, IEnvelopeSerializer serializer) =>
    (IMessage)serializer.DeserializeMessage(new MessageEnvelope<JsonElement> {
      MessageId = source.MessageId,
      DispatchContext = source.DispatchContext,
      Hops = [],
      Payload = _withoutDiscriminator(sentInner),
    }, storedName);

  /// <summary>A child as it is stored on its own: without the discriminator that named its type inside the composite.</summary>
  private static JsonElement _withoutDiscriminator(JsonElement inner) {
    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartObject();
      foreach (var member in inner.EnumerateObject().Where(static member => !member.NameEquals("$type"u8))) {
        member.WriteTo(writer);
      }
      writer.WriteEndObject();
    }
    return JsonElement.Parse(buffer.WrittenSpan);
  }

  /// <summary>
  /// Builds one child inbox message from an inner event, inheriting the composite's identity context.
  /// AOT-clean: the child envelope is a concrete <see cref="MessageEnvelope{T}"/> of
  /// <see cref="IMessage"/>; <see cref="IEnvelopeSerializer.SerializeEnvelope{TMessage}"/> derives the
  /// wire type from the inner event's runtime type, so no reflective generic-method binding is needed.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Writes one inbox row for a fan-out child. Every argument is a column of that row or the resolver its value comes from, so a parameter object would be the row itself, assembled a step earlier and handed back in.")]
  private static InboxMessage _buildChildInbox(
      IMessage inner,
      JsonElement? sentInner,
      // The name its sender used, when that is not the type's current one; the child is stored under it.
      string? sentTypeName,
      ICompositeEvent composite,
      IMessageEnvelope source,
      List<MessageHop> childHops,
      Guid? originalId,
      int ordinal,
      Guid originOverride,
      long? sequenceOverride,
      long? streamVersion,
      IEnvelopeSerializer serializer,
      IEventTypeProvider? eventTypeProvider,
      IEventMarkerResolver? eventMarkerResolver,
      IEphemeralModeResolver? ephemeralModeResolver,
      IStreamIdExtractor? streamIdExtractor) {
    // Phase B: a re-delivery bundle names the ORIGIN its events were emitted by, and each child's
    // ORIGINAL commit sequence — windowed integrity accounting keys on both, so a repaired window
    // must recount under the identity the live delivery would have carried.
    var sourceServiceId = originOverride != Guid.Empty ? originOverride : source.SourceServiceId;
    var sourceCommitSequence = sequenceOverride ?? source.SourceCommitSequence;
    // The child's type; its id is derived from it the one canonical way every path uses (#2266).
    var innerType = inner.GetType();
    int? childFingerprint = null;
    Guid childId;
    if (originalId is { } oid) {
      childId = oid;
    } else {
      // From the name its sender used, so a consumer released before the rename and one released after it agree.
      childId = CompositeChildIdentity.ForChild(
        source.MessageId.Value, ordinal, sentTypeName ?? CompositeChildIdentity.HashedTypeName(innerType), out var derivedFingerprint);
      childFingerprint = derivedFingerprint;
    }
    // #3372: what the composite's sender said this child is, for a payload kept as sent.
    var sentContract = source.Contract?.Inner is { } contracts && ordinal < contracts.Count ? contracts[ordinal] : null;
    MessageEnvelope<TPayload> envelopeOf<TPayload>(TPayload payload) => new() {
      Contract = null,   // said when the child is serialized here
      Version = source.Version,
      DispatchContext = source.DispatchContext,
      // Identity-preserving composites (re-delivery) keep the child's ORIGINAL id — consumer
      // convergence rides the event-id conflict skip. Everything else derives its id from the composite,
      // the ordinal and the type (#737): a second expansion of the same composite yields the same rows
      // and the inbox primary key absorbs the repeat instead of storing a second copy.
      MessageId = new MessageId(childId),
      // #2832: a derived child carries the fingerprint of its derivation; a carried original id carries none.
      DerivationFingerprint = childFingerprint,
      Payload = payload,
      // Composite-lineage hop chain (shared by reference across the batch): the creation hop traces
      // each child back to the parent composite; the composite's own journey follows for audit.
      Hops = childHops,
      SourceServiceId = sourceServiceId,
      SourceCommitSequence = sourceCommitSequence,
      SourceStreamVersion = streamVersion,   // #3216: the version its origin appended it at, when the composite carries it
      CausedByServiceId = source.CausedByServiceId,
      CausedByCommitSequence = source.CausedByCommitSequence,
      // Phase S: a state-only bundle's children are state-only too — event-stored and projected,
      // never fired at trigger receptors.
      StateOnly = source.StateOnly,
      Priority = source.Priority,   // a fan-out never re-decides the number: every child carries the composite's
      // No-rebroadcast guard (Phase D): the child is confined to the inbox → event-store → local path.
      // The outbox-enqueue boundary drops any message whose source envelope carries this flag.
      Flags = EventFlags.NoRebroadcast,
    };

    SerializedEnvelope serialized;
    if (sentInner is { } represented && sentTypeName is not null && StoredTypeResolver.StandInsOf(sentTypeName).Count > 0) {
      // #3374: a stand-in holds only what this service needs of the message, so it is never what is stored.
      serialized = new(EnvelopeSerializer.ToStorageForm(envelopeOf(inner), _withoutDiscriminator(represented), sentContract), EnvelopeTypeNameHelper.Format(sentTypeName), sentTypeName);
    } else {
      serialized = serializer.SerializeEnvelope(envelopeOf(inner));
      if (sentInner is { } sent && !DataProtection.ProtectedTypes.IsProtected(innerType)) {
        // #3389: the child its sender wrote, with the fields this build does not know. A protected type keeps the payload
        // just serialized, which is what seals a member an older sender sent unsealed.
        serialized = serialized with { JsonEnvelope = EnvelopeSerializer.ToStorageForm(serialized.JsonEnvelope, _withoutDiscriminator(sent), sentContract) };
      }
    }
    serialized.JsonEnvelope.Priority = source.Priority;   // the storage form carries it whatever the serializer copied
    var messageTypeName = sentTypeName ?? serialized.MessageType;

    // Positive classification (#736): the IEvent marker is authoritative and the catalog can only add to
    // it; a catalog miss never demotes an event to a command.
    var isEvent = inner is IEvent
      || (eventTypeProvider is { IsAvailable: true } && EventTypeMatchingHelper.IsEventType(messageTypeName, eventTypeProvider.GetEventTypes()));

    var streamId = StreamIdentity.OfFanoutChild(recorded: null, inner, composite, source, streamIdExtractor);
    if (isEvent) {
      StreamIdGuard.ThrowIfEmpty(streamId, childId, "InboxDispatch.CompositeFanout", messageTypeName);
    }

    var simpleTypeName = TypeNameFormatter.GetSimpleName(messageTypeName);
    var handlerName = simpleTypeName + "Handler";

    return new InboxMessage {
      MessageId = childId,
      HandlerName = handlerName,
      Priority = source.Priority,
      Envelope = serialized.JsonEnvelope,
      EnvelopeType = sentTypeName is null ? serialized.EnvelopeType : EnvelopeTypeNameHelper.Format(sentTypeName),
      StreamId = streamId,
      IsEvent = isEvent,
      // Children are confined to the inbox → event-store → local-processing path; they never outbox
      // (the composite already crossed the wire). Defense 1 is hop-based echo suppression (children
      // share the composite's Hops). Defense 2 (Phase D) is this explicit NoRebroadcast marker, which
      // the outbox-enqueue boundary hard-checks — turning the invariant into an enforced guard.
      // The inner event's OWN marker flags ride along: a collective/ephemeral event inside a
      // composite must behave on this service exactly as a locally-emitted one — losing Collective
      // here means the emit chain never routes the child to the collective sink.
      Flags = EventFlagsDeriver.Derive(inner, messageTypeName, eventMarkerResolver, ephemeralModeResolver)
            | EventFlags.NoRebroadcast,
      Scope = source.GetCurrentPerspectiveScope(),
      Metadata = new EnvelopeMetadata {
        MessageId = serialized.JsonEnvelope.MessageId,
        Hops = serialized.JsonEnvelope.Hops,
        DispatchContext = serialized.JsonEnvelope.DispatchContext,
        // #2350: a superseding child keeps its key and group, as the dispatch path stamps them on a direct delivery.
        SupersedingKey = Lifecycle.SupersedingEvents.KeyOf(inner),
        SupersedingGroup = Lifecycle.SupersedingEvents.GroupOf(inner),
        // #2850: and the subjects of a protected child.
        SubjectIds = DataProtection.ProtectedTypes.SubjectIdsOf(inner),
        Contract = serialized.JsonEnvelope.Contract,
      },
      MessageType = messageTypeName,
      SourceServiceId = sourceServiceId,
      SourceCommitSequence = sourceCommitSequence,
      SourceStreamVersion = streamVersion,
    };
  }

  /// <summary>
  /// #3216: the child positions an ordinary composite's envelope carries by ordinal (its children's commit sequences and
  /// stream versions at the origin). A composite that carries its children's identity carries their positions itself, so
  /// its envelope's are not read.
  /// </summary>
  private static (IReadOnlyList<long>? Sequences, IReadOnlyList<long>? Versions) _carriedPositions(
      IIdentityPreservingComposite? identityComposite, IMessageEnvelope source) =>
    identityComposite is null ? (source.InnerSourceCommitSequences, source.InnerSourceStreamVersions) : (null, null);

  /// <summary>The position carried for the child at <paramref name="ordinal"/>, or null when none is (zero is none).</summary>
  private static long? _carried(IReadOnlyList<long>? positions, int ordinal) =>
    positions is not null && ordinal < positions.Count && positions[ordinal] > 0 ? positions[ordinal] : null;

  /// <summary>
  /// Builds the hop chain every fan-out child shares: a fresh creation hop whose <c>CausationId</c> is
  /// the composite's MessageId and <c>CausationType</c> is the composite type name (so all children of
  /// one composite group under, and trace back to, that composite), carrying the composite's
  /// correlation and stream metadata; the composite's own hops follow as journey/audit history.
  /// </summary>
  private static List<MessageHop> _buildLineageHops(ICompositeEvent composite, IMessageEnvelope source) {
    var sourceFirstHop = source.Hops?.FirstOrDefault();
    var lineageHop = new MessageHop {
      Type = HopType.Current,
      ServiceInstance = sourceFirstHop?.ServiceInstance ?? ServiceInstanceInfo.Unknown,
      Timestamp = DateTimeOffset.UtcNow,
      CausationId = source.MessageId,
      CausationType = TypeNameFormatter.SimpleName(composite.GetType()),
      // Same shared rescue chain as every other cascade site (hop → ambient parent → fresh root).
      CorrelationId = Observability.CascadeContext.ResolveInheritedIdentity(source).Correlation,
      // Carry the composite's stream metadata (AggregateId) + scope so the child's hop chain is
      // self-consistent for stream resolution and security extraction.
      Metadata = sourceFirstHop?.Metadata,
      Scope = sourceFirstHop?.Scope,
    };
    var hops = new List<MessageHop>(1 + (source.Hops?.Count ?? 0)) { lineageHop };
    if (source.Hops is { Count: > 0 }) {
      hops.AddRange(source.Hops);
    }
    return hops;
  }

  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Composite '{Composite}' dropped a null inner event at position {Position} under independent atomicity (first drop this fan-out)."
  )]
  private static partial void LogNullInnerDropped(ILogger logger, string composite, int position);

  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Composite '{Composite}' dropped an inner event that failed to serialize under independent atomicity (first drop this fan-out)."
  )]
  private static partial void LogInnerSerializeDropped(ILogger logger, Exception ex, string composite);

  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Composite '{Composite}' dropped {DroppedCount} inner event(s) under independent atomicity; see the first-drop detail logged above."
  )]
  private static partial void LogDroppedSummary(ILogger logger, string composite, int droppedCount);

  [LoggerMessage(
    Level = LogLevel.Information,
    Message = "Composite '{Composite}' carried {UnresolvedCount} inner event(s) whose type this service could not resolve; they were skipped, as no consumer here can exist for a type it cannot name. If this service does handle one of them, its JSON metadata is missing from the service's context."
  )]
  private static partial void LogUnresolvedInnerSkipped(ILogger logger, string composite, int unresolvedCount);
}
