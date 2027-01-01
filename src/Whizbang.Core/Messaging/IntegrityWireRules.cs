// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3215: how each message the stream-integrity loop sends is split when it does not fit the transport
/// (<see cref="IntegrityWire"/>), and which control-plane messages travel some other way. Each split gives parts that are
/// each strictly smaller than the message, that the addressee reads correctly one by one, and that a release before the
/// split reads correctly too; a message with nothing left to split is indivisible.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="RequestIntegrityManifest"/>: an ask naming streams (<see cref="RequestIntegrityManifest.StreamIds"/>) is
/// asked in halves, each answered for its own streams. Its stream start questions are bounded before they are claimed
/// (<see cref="IntegrityWire.MostThatFit{TMessage}"/>), and the type set and its rule fingerprint are indivisible: the
/// pair guard and the seal read them whole.</item>
/// <item><see cref="IntegrityManifest"/>: the stream starts move to answers of their own (the digest answer keeps an empty
/// list, so the asker settles nothing from it), then the proof of what the requester wrote, then a stream-level page is
/// halved, then the announced cut floors are halved (a floor left out only holds a seal, never masks a gap), and last a
/// type-level answer is halved (it then compares but does not seal: the origin shortens its window to fit one message
/// first, and the halves of a chunk that named its answer name none, #3293).</item>
/// <item><see cref="RequestOriginPositions"/>: the asked events are halved, each half carrying the held events under its
/// own composite prefixes.</item>
/// <item><see cref="OriginPositionsAnswer"/>: the answered events are halved; each is applied on its own.</item>
/// <item><see cref="RequestRedeliveryCommand"/>: indivisible: its answer is reconciled against the request as a whole, and
/// every sender already bounds what one request names.</item>
/// <item><see cref="IntegrityCheckpoint"/>: indivisible: a consumer reads its counts as the whole of its window.</item>
/// </list>
/// </remarks>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityWireRulesTests.cs</tests>
public static class IntegrityWireRules {
  /// <summary>The messages the integrity loop sends on <see cref="IntegrityWire"/>, each with the name a log line gives its kind.</summary>
  public static IReadOnlyDictionary<Type, string> Kinds { get; } = new Dictionary<Type, string> {
    [typeof(RequestIntegrityManifest)] = "manifest request",
    [typeof(IntegrityManifest)] = "manifest answer",
    [typeof(RequestOriginPositions)] = "origin position request",
    [typeof(OriginPositionsAnswer)] = "origin position answer",
    [typeof(RequestRedeliveryCommand)] = "redelivery request",
    [typeof(IntegrityCheckpoint)] = "checkpoint",
  }.ToFrozenDictionary();

  /// <summary>
  /// The integrity messages that never travel on <see cref="IntegrityWire"/>, each with why it needs no bound of the
  /// wire's. Every message an integrity receptor is registered for is named here or in <see cref="Kinds"/>; a test that
  /// runs the receptor registrations fails on one that is in neither.
  /// </summary>
  public static IReadOnlyDictionary<Type, string> NotOnTheIntegrityWire { get; } = new Dictionary<Type, string> {
    [typeof(BackfillWindowAnswer)] =
      "a backfill window's answer is a handful of numbers, never near a limit, sent by the redelivery pump with its bundles, " +
      "which the pump fits to the transport itself (#2704)",
  }.ToFrozenDictionary();

  /// <summary>
  /// The parts <paramref name="payload"/> is split into when it does not fit the transport, in the order they are sent;
  /// null when it cannot be split further.
  /// </summary>
  /// <typeparam name="TMessage">The message type.</typeparam>
  /// <param name="payload">The message.</param>
  /// <returns>The parts, each strictly smaller than the message, or null.</returns>
  public static IReadOnlyList<TMessage>? Split<TMessage>(TMessage payload) where TMessage : class =>
    payload switch {
      RequestIntegrityManifest ask => (IReadOnlyList<TMessage>?)SplitManifestRequest(ask),
      IntegrityManifest answer => (IReadOnlyList<TMessage>?)SplitManifest(answer),
      RequestOriginPositions ask => (IReadOnlyList<TMessage>?)SplitOriginPositionRequest(ask),
      OriginPositionsAnswer answer => (IReadOnlyList<TMessage>?)SplitOriginPositionsAnswer(answer),
      _ => null,
    };

  /// <summary>
  /// An ask naming two or more streams, in halves; a whole-history type-level re-check of two or more types, in halves of
  /// its types, each with its rules for those types; null otherwise.
  /// </summary>
  /// <param name="ask">The ask.</param>
  /// <returns>The parts, or null.</returns>
  public static IReadOnlyList<RequestIntegrityManifest>? SplitManifestRequest(RequestIntegrityManifest ask) {
    ArgumentNullException.ThrowIfNull(ask);
    if (ask.StreamIds is { Count: >= 2 } streams) {
      var (first, second) = _halves(streams);
      return [ask with { StreamIds = first }, ask with { StreamIds = second }];
    }
    // A type-level re-check over the whole history is answered per type it names (#2928), seals nothing and walks nothing,
    // so each half is a whole re-check of its own types.
    if (ask is { Recheck: true, Level: ManifestLevel.Types, Windowed: false, EventTypes.Count: >= 2 }) {
      var (first, second) = _halves(ask.EventTypes);
      return [_withTypes(ask, first), _withTypes(ask, second)];
    }
    return null;
  }

  private static RequestIntegrityManifest _withTypes(RequestIntegrityManifest ask, List<string> types) =>
    ask with { EventTypes = types, RuleFingerprint = ask.RuleFingerprint is { } rules ? RulesFor(rules, types) : null };

  /// <summary>
  /// The part of <paramref name="rules"/> that covers <paramref name="types"/> (the wire names an ask carries): the hashes
  /// of those types alone, in every form, under the same versions, with the fingerprint over them.
  /// </summary>
  /// <param name="rules">The rules the whole message carried.</param>
  /// <param name="types">The event types the part asks about.</param>
  /// <returns>The rules the part carries.</returns>
  public static RuleFingerprint RulesFor(RuleFingerprint rules, IReadOnlyCollection<string> types) {
    ArgumentNullException.ThrowIfNull(rules);
    ArgumentNullException.ThrowIfNull(types);
    var covered = types.Select(RuleTypeName.Of).ToHashSet(StringComparer.Ordinal);
    List<int> kept = [.. Enumerable.Range(0, rules.Types.Count).Where(i => covered.Contains(rules.Types[i].Type))];
    List<TypeRuleHash> hashes = [.. kept.Select(i => rules.Types[i])];
    return rules with {
      Fingerprint = new Whizbang.Rules.RuleSet(rules.SemanticsVersion, rules.EligibilitySqlVersion,
        hashes.ToDictionary(h => h.Type, h => h.Hash, StringComparer.Ordinal)).Fingerprint(),
      Types = hashes,
      Forms = [.. rules.Forms.Select(f => f with { Hashes = f.Hashes.Count == rules.Types.Count ? [.. kept.Select(i => f.Hashes[i])] : f.Hashes })],
    };
  }

  /// <summary>
  /// An answer's next split (see the type's remarks); null when nothing is left to split.
  /// </summary>
  /// <param name="answer">The answer.</param>
  /// <returns>The parts, or null.</returns>
  public static IReadOnlyList<IntegrityManifest>? SplitManifest(IntegrityManifest answer) {
    ArgumentNullException.ThrowIfNull(answer);
    // An empty list, never null, on every part that does not carry the starts: an answer without the field reads, to the
    // asker, as one from an origin that cannot answer them at all.
    IReadOnlyList<StreamStartAnswer>? noStarts = answer.StreamStarts is null ? null : [];
    var alone = _alone(answer) with { StreamStarts = noStarts };
    if (answer.StreamStarts is { Count: > 0 } starts) {
      return _splitStarts(answer, starts, alone, noStarts);
    }
    if (answer.ReceivedFromRequester is not null || answer.RequesterLaneDigests is not null) {
      return _splitProof(answer, alone);
    }
    if (answer.Level == ManifestLevel.Streams && answer.Digests.Count >= 2) {
      return _digestHalves(answer, streamLevel: true);
    }
    if (answer.CutFloors is { Count: > 0 } floors) {
      return [answer with { CutFloors = floors.Count >= 2 ? [.. floors.Take(floors.Count / 2)] : null }];
    }
    return answer.Digests.Count >= 2 ? _digestHalves(answer, streamLevel: false) : null;
  }

  // The starts move to an answer of their own; an answer of starts alone is halved.
  private static List<IntegrityManifest>? _splitStarts(IntegrityManifest answer, IReadOnlyList<StreamStartAnswer> starts,
      IntegrityManifest alone, IReadOnlyList<StreamStartAnswer>? noStarts) {
    if (!_carriesOnlyStarts(answer)) {
      return [answer with { StreamStarts = noStarts }, alone with { StreamStarts = starts }];
    }
    if (starts.Count < 2) {
      return null;
    }
    var (first, second) = _halves(starts);
    return [answer with { StreamStarts = first }, answer with { StreamStarts = second }];
  }

  // The proof moves to an answer of its own; a proof alone halves what was received, the lanes and the origin's own
  // events of them travelling together.
  private static List<IntegrityManifest>? _splitProof(IntegrityManifest answer, IntegrityManifest alone) {
    if (!_carriesOnlyProof(answer)) {
      return [
        answer with { ReceivedFromRequester = null, RequesterLaneDigests = null, OriginOwnEventIds = null },
        alone with {
          ReceivedFromRequester = answer.ReceivedFromRequester,
          RequesterLaneDigests = answer.RequesterLaneDigests,
          OriginOwnEventIds = answer.OriginOwnEventIds,
        },
      ];
    }
    if (answer.ReceivedFromRequester is not { Count: >= 2 } received) {
      return null;
    }
    var (first, second) = _halves(received);
    return [
      answer with { ReceivedFromRequester = first },
      answer with { ReceivedFromRequester = second, RequesterLaneDigests = null, OriginOwnEventIds = null },
    ];
  }

  /// <summary>An ask about two or more events, in halves, each with the held events under its own prefixes; null otherwise.</summary>
  /// <param name="ask">The ask.</param>
  /// <returns>The parts, or null.</returns>
  public static IReadOnlyList<RequestOriginPositions>? SplitOriginPositionRequest(RequestOriginPositions ask) {
    ArgumentNullException.ThrowIfNull(ask);
    if (ask.EventIds.Count < 2) {
      return null;
    }
    var (first, second) = _halves(ask.EventIds);
    // #3345: each half says where its own events are held.
    return [_withPositionsOf(_withHeldOf(ask, first)), _withPositionsOf(_withHeldOf(ask, second))];
  }

  /// <summary>An answer naming two or more events, in halves; null otherwise.</summary>
  /// <param name="answer">The answer.</param>
  /// <returns>The parts, or null.</returns>
  public static IReadOnlyList<OriginPositionsAnswer>? SplitOriginPositionsAnswer(OriginPositionsAnswer answer) {
    ArgumentNullException.ThrowIfNull(answer);
    var total = answer.Positions.Count + answer.NotYetStamped.Count + answer.Unknown.Count;
    if (total < 2) {
      return null;
    }
    // Halved over the three lists in order, so neither half is empty.
    var half = total / 2;
    var positions = Math.Min(half, answer.Positions.Count);
    var notYet = Math.Min(half - positions, answer.NotYetStamped.Count);
    var unknown = half - positions - notYet;
    return [
      _withPurgedOf(answer with {
        Positions = [.. answer.Positions.Take(positions)],
        NotYetStamped = [.. answer.NotYetStamped.Take(notYet)],
        Unknown = [.. answer.Unknown.Take(unknown)],
      }),
      _withPurgedOf(answer with {
        Positions = [.. answer.Positions.Skip(positions)],
        NotYetStamped = [.. answer.NotYetStamped.Skip(notYet)],
        Unknown = [.. answer.Unknown.Skip(unknown)],
      }),
    ];
  }

  // #3345: where the asked events of the part are held.
  private static RequestOriginPositions _withPositionsOf(RequestOriginPositions part) {
    if (part.HeldPositions is not { } held) {
      return part;
    }
    var asked = part.EventIds.ToHashSet();
    return part with { HeldPositions = [.. held.Where(h => asked.Contains(h.EventId))] };
  }

  // #3345: the events proven purged that the part answers unknown.
  private static OriginPositionsAnswer _withPurgedOf(OriginPositionsAnswer part) {
    if (part.Purged is not { } purged) {
      return part;
    }
    var unknown = part.Unknown.ToHashSet();
    return part with { Purged = [.. purged.Where(unknown.Contains)] };
  }

  // The held events whose composite prefix (the first 80 bits, as the store reads them) is one of the asked events'.
  private static RequestOriginPositions _withHeldOf(RequestOriginPositions ask, List<Guid> eventIds) {
    if (ask.HeldUnderAskedPrefixes is not { } held) {
      return ask with { EventIds = eventIds };
    }
    var prefixes = eventIds.Select(_prefix).ToHashSet(StringComparer.Ordinal);
    return ask with { EventIds = eventIds, HeldUnderAskedPrefixes = [.. held.Where(h => prefixes.Contains(_prefix(h.EventId)))] };
  }

  private static string _prefix(Guid id) => id.ToString("N")[..20];

  private static List<IntegrityManifest> _digestHalves(IntegrityManifest answer, bool streamLevel) {
    var (first, second) = _halves(answer.Digests);
    // More than one chunk: the asker compares each, and certifies no window and judges no silence from either.
    var chunks = Math.Max(answer.ChunkCount, 1) + 1;
    return [_withDigests(answer, first, chunks, streamLevel), _withDigests(answer, second, chunks, streamLevel)];
  }

  private static IntegrityManifest _withDigests(IntegrityManifest answer, List<StreamDigest> digests, int chunks, bool streamLevel) {
    if (!streamLevel) {
      // #3293: both parts would claim the chunk's place in its answer, so neither names the answer: they compare, and the
      // window records its seal stop instead of being certified from a part.
      return answer with { Digests = digests, ChunkCount = chunks, AnswerId = null, ChunkIndex = null };
    }
    var streams = digests.Select(d => d.StreamId).ToHashSet();
    List<StreamCutFloor>? floors = answer.CutFloors is null ? null : [.. answer.CutFloors.Where(f => streams.Contains(f.StreamId))];
    List<Guid>? uncomparable = answer.UncomparableStreamIds is null ? null : [.. answer.UncomparableStreamIds.Where(streams.Contains)];
    return answer with {
      Digests = digests,
      ChunkCount = chunks,
      CutFloors = floors is { Count: > 0 } ? floors : null,
      UncomparableStreamIds = uncomparable is { Count: > 0 } ? uncomparable : null,
    };
  }

  // An answer that carries nothing but what identifies it: the shape an origin answers a proof alone in (#2665), which
  // every release reads without comparing anything.
  private static IntegrityManifest _alone(IntegrityManifest answer) => new() {
    ManifestStreamId = answer.ManifestStreamId,
    OriginServiceId = answer.OriginServiceId,
    OriginServiceName = answer.OriginServiceName,
    Level = answer.Level,
    ChunkCount = 1,
    WindowNumber = answer.WindowNumber,
    Recheck = answer.Recheck,
    RuleFingerprint = answer.RuleFingerprint,
    RequestId = answer.RequestId,
    TraceParent = answer.TraceParent,
  };

  private static bool _carriesOnlyStarts(IntegrityManifest answer) =>
    answer == (_alone(answer) with { StreamStarts = answer.StreamStarts, Digests = answer.Digests }) && answer.Digests.Count == 0;

  private static bool _carriesOnlyProof(IntegrityManifest answer) =>
    answer == (_alone(answer) with {
      StreamStarts = answer.StreamStarts,
      Digests = answer.Digests,
      ReceivedFromRequester = answer.ReceivedFromRequester,
      RequesterLaneDigests = answer.RequesterLaneDigests,
      OriginOwnEventIds = answer.OriginOwnEventIds,
    }) && answer.Digests.Count == 0;

  private static (List<T> First, List<T> Second) _halves<T>(IReadOnlyList<T> items) {
    var half = items.Count / 2;
    return ([.. items.Take(half)], [.. items.Skip(half)]);
  }
}
