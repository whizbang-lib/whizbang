// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The order a replay folds a stream's events in. Used by every path that re-derives a row from the stream it
/// read: the rewind and the rebuild.
/// </summary>
/// <remarks>
/// <para>
/// Two steps. First the batch takes its <b>local order</b>, one comparator per batch, chosen by what the batch can prove:
/// </para>
/// <list type="number">
/// <item><description><b>Stream order</b>, when every event carries the version the local store appended it
/// at (<see cref="MessageEnvelope{T}.LocalStreamVersion"/>). That is the order the stream was written in and the
/// order the live apply folded it in. A commit sequence only records when the stamper reached a row: rows stamped
/// after the fact carry sequences unrelated to their versions, and folding by them applied a stream's last event
/// first, so a rebuild or a rewind left the row holding an older value (#1352).</description></item>
/// <item><description>Otherwise <b>commit order</b>, when every event carries its local stamp. An event id is
/// minted by whoever produced the event and records when, not when the stream stored it: a seed, an import or a
/// slow transaction can commit an event whose id sorts after events committed later. Folding by id then applies
/// the stream's first event last and checkpoints on it (#1331).</description></item>
/// <item><description>Any unstamped event (stamper lag) falls the whole batch back to id order, because a partial
/// mix would interleave two orderings.</description></item>
/// </list>
/// <para>
/// Then <b>origin order within each origin's slots</b> (#2257). An event received from another service carries its
/// origin (<see cref="MessageEnvelope{T}.SourceServiceId"/>, non-empty) and its position there
/// (<see cref="MessageEnvelope{T}.SourceCommitSequence"/>, positive). A receiver stores events in arrival order, which
/// delivery across topics and partitions, and integrity redelivery, do not keep in the origin's order: an update the
/// origin committed before a delete can arrive after it. So the places each origin's events hold in the local order are
/// kept, and the origin's events are dealt into those places in origin order. Local and origin-less events keep their
/// places, and the interleaving of different origins stays the arrival order, the only order the receiver knows between
/// them. A stream with one origin throughout therefore replays in pure origin order, and a stream with no origins in
/// pure local order.
/// </para>
/// <para>
/// An event of an origin that carries no origin position (a redelivery that lost it) is still that origin's event: it is
/// dealt into the origin's slots too, placed among the positioned events by its id, which the origin minted in the order
/// it produced its events (#2379). Kept in its arrival slot instead, an older event redelivered late replayed after the
/// newer one it preceded.
/// </para>
/// <para>
/// <b>A composite's child takes its composite's place (#3216).</b> An ordinary composite carries no origin position, so its
/// children are received without one, and each child's id is derived from the composite's: the composite's first 80 bits,
/// then the child's ordinal, then a hash. Every event the composite's handling emitted shares those 80 bits, so a child's
/// own id sorts at random against them, and a first child could be folded before the event that created its stream. Where
/// the rules above would place an event with no position by its id, a child the receiver expanded (its first hop names the
/// composite, and its id is <see cref="CompositeChildIdentity.ForChild(Guid, int, Type)"/> of it) is placed by its
/// composite's id instead, which carries the composite's own emission ordinal, and its own id (its ordinal among its
/// siblings) breaks the tie. Its SQL twin recognizes the same children from the stored first hop and type. The composite's
/// id is raised to the top of its ordinal (<see cref="CompositeChildIdentity.PlaceOf"/>), so a child follows every event that
/// shares its composite's prefix and ordinal: a composite emitted by a receptor of the stream's creating event shares both
/// with it, and its children still follow creation. A producer of this release sends each child's own origin position,
/// which places it exactly; this rule is for children from older producers and those stored before.
/// </para>
/// <para>
/// Which of an origin's two positions decides first is the <see cref="StreamOrderRule"/> in force (#2994). Under
/// <see cref="StreamOrderRule.VersionFirst"/> two events that both carry an origin stream version are ordered by it,
/// whatever their commit sequences say: sequences stamped before the stamper followed a stream's versions can be inverted
/// within a stream, and folding by them applied an update before the event that created its row. The commit sequence
/// decides only when either event lacks a version. <see cref="StreamOrderRule.SequenceFirst"/> is the rule of every
/// earlier release, kept while an instance of one can still be live.
/// </para>
/// <para>
/// Ties break on the id's canonical text, so the order is total and the same on every run.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives#rebuild</docs>
/// <docs>fundamentals/event-store/origin-version-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReplayEventOrderTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReplayEventOrderVersionFirstTests.cs</tests>
public static class ReplayEventOrder {
  /// <summary>
  /// Returns <paramref name="events"/> in replay order. A batch of zero or one event is returned as it is.
  /// </summary>
  /// <param name="events">The events read for one stream.</param>
  /// <param name="rule">The stream order rule in force (<see cref="IStreamOrderRuleSource"/>).</param>
  /// <returns>The same events, ordered for folding.</returns>
  public static IReadOnlyList<MessageEnvelope<IEvent>> Order(IReadOnlyList<MessageEnvelope<IEvent>> events, StreamOrderRule rule) {
    ArgumentNullException.ThrowIfNull(events);
    // A row folded from several streams arrives merged across them (RebuildRowRouting.Merge); ordering it as one
    // stream would sort it by versions of different streams (#1820).
    if (events.Count < 2 || events is MergedReplayBatch) {
      return events;
    }
    return _inOriginOrderWithinTheirSlots(_localOrder(events), rule);
  }

  private static MessageEnvelope<IEvent>[] _localOrder(IReadOnlyList<MessageEnvelope<IEvent>> events) {
    if (events.All(e => e.LocalStreamVersion.HasValue)) {
      return [.. events.OrderBy(e => e.LocalStreamVersion!.Value).ThenBy(TieBreak, StringComparer.Ordinal)];
    }
    if (events.All(e => e.LocalCommitSequence.HasValue)) {
      return [.. events.OrderBy(e => e.LocalCommitSequence!.Value).ThenBy(TieBreak, StringComparer.Ordinal)];
    }
    // The one id fallback (#2551): nothing positional exists for an event that carries neither a version nor a commit
    // sequence. The id's canonical text, compared ordinally, is the order Postgres gives a uuid, so this is the same
    // comparison the receive order (574) uses for an event with no origin position.
    return [.. events.OrderBy(static e => e.MessageId.Value.ToString("D"), StringComparer.Ordinal)];
  }

  // #2257: each origin's events dealt, in origin order, into the places that origin holds in the local order. #2379, #2800:
  // an event of the origin with no origin position takes its place among them by its origin stream version, else its id.
  private static MessageEnvelope<IEvent>[] _inOriginOrderWithinTheirSlots(MessageEnvelope<IEvent>[] local, StreamOrderRule rule) =>
    InOriginOrderWithinTheirSlots(local, e => e.SourceServiceId, e => e.SourceCommitSequence, e => e.SourceStreamVersion,
      e => e.MessageId.Value, rule, CompositeOf);

  /// <summary>
  /// The composite <paramref name="envelope"/> was expanded from (#3216): the message its first hop names as its cause,
  /// when its id is the child id derived from that message, its ordinal and its type; otherwise null.
  /// </summary>
  /// <param name="envelope">A stored event.</param>
  /// <returns>The composite's id, or null when the event is not a composite's derived child.</returns>
  internal static Guid? CompositeOf(MessageEnvelope<IEvent> envelope) =>
    envelope.Hops.Count > 0
      && envelope.Hops[0].CausationId is { } cause
      && CompositeChildIdentity.IsDerivedChild(envelope.MessageId.Value, cause.Value, envelope.Payload?.GetType())
      ? cause.Value
      : null;

  /// <summary>
  /// Deals each origin's items, in the origin's order, into the places that origin holds in <paramref name="local"/>
  /// (#2257, #2379, #2800). Items whose origin is <see cref="Guid.Empty"/> (local) keep their places, and so does the
  /// interleaving of different origins. The one C# implementation of a stream's order by its origins: a replay folds by
  /// it, and the received-stream re-sequence (#1629) stores by its SQL twin, <c>wh_received_stream_order</c>, which a
  /// property test holds to it (#3132). No other C# path orders a stream by its origins
  /// (<c>StreamOrderOneImplementationGuardTests</c>).
  /// </summary>
  /// <typeparam name="T">An event, or a stored row standing for one.</typeparam>
  /// <param name="local">The items in local order. Written in place and returned.</param>
  /// <param name="origin">The service the item was received from; <see cref="Guid.Empty"/> for a local item.</param>
  /// <param name="originSequence">Its commit sequence at the origin; zero or less when it carries none.</param>
  /// <param name="originVersion">Its stream version at the origin; null (or zero or less) when it carries none.</param>
  /// <param name="id">Its id.</param>
  /// <param name="rule">The stream order rule in force.</param>
  /// <param name="compositeOf">#3216: the composite an item was expanded from, or null when it is not a composite's derived
  /// child. An item with no origin position that has one is placed by the composite's id, its own id breaking the tie.</param>
  /// <returns><paramref name="local"/>, each origin's items now in the origin's order.</returns>
  internal static T[] InOriginOrderWithinTheirSlots<T>(
      T[] local, Func<T, Guid> origin, Func<T, long> originSequence, Func<T, long?> originVersion, Func<T, Guid> id,
      StreamOrderRule rule, Func<T, Guid?> compositeOf) {
    // #3216: the id an item without a commit sequence is placed by (asked only for such an item): its composite's place
    // (the composite's id at the top of its ordinal, CompositeChildIdentity.PlaceOf), for a composite's child that carries
    // no version either; its own otherwise.
    Guid place(T item) =>
      originVersion(item) is not > 0 && compositeOf(item) is { } composite ? CompositeChildIdentity.PlaceOf(composite) : id(item);
    var slotsByOrigin = new Dictionary<Guid, List<int>>();
    for (var i = 0; i < local.Length; i++) {
      var from = origin(local[i]);
      if (from == Guid.Empty) {
        continue;
      }
      if (!slotsByOrigin.TryGetValue(from, out var slots)) {
        slotsByOrigin[from] = slots = [];
      }
      slots.Add(i);
    }
    var ordered = local;
    foreach (var slots in slotsByOrigin.Values.Where(s => s.Count > 1)) {
      // Read before any write: each origin's slots are its own, so dealing one origin never moves another's events.
      var inOriginOrder = _inOriginOrder([.. slots.Select(i => local[i])], originSequence, originVersion, id, place, rule);
      for (var k = 0; k < slots.Count; k++) {
        ordered[slots[k]] = inOriginOrder[k];
      }
    }
    return ordered;
  }

  /// <summary>
  /// One origin's events in the origin's order, by the rule in force (#2994).
  /// </summary>
  /// <remarks>
  /// <para>
  /// Under <see cref="StreamOrderRule.VersionFirst"/> the events that carry an origin stream version are the backbone, in
  /// version order (ties on the id's canonical text). An event without a version keeps, among the others without one,
  /// the order it had before (<see cref="_bySequenceFirst{T}"/>), and goes before the first backbone event it precedes: by
  /// the commit sequences when both carry one, by id otherwise (it has no sequence, or the backbone event has none), and
  /// after the whole backbone when it precedes none. So two versioned events are always in version order, a stream with
  /// no versions orders exactly as before, and a mixed one has one total order that is the same on every run.
  /// </para>
  /// </remarks>
  /// <param name="events">The events of one origin.</param>
  /// <param name="originSequence">An event's commit sequence at the origin.</param>
  /// <param name="originVersion">An event's stream version at the origin.</param>
  /// <param name="id">An event's id.</param>
  /// <param name="place">The id an event without a position is placed by (#3216).</param>
  /// <param name="rule">The stream order rule in force.</param>
  /// <returns>The same events in the origin's order.</returns>
  private static List<T> _inOriginOrder<T>(
      List<T> events, Func<T, long> originSequence, Func<T, long?> originVersion, Func<T, Guid> id, Func<T, Guid> place,
      StreamOrderRule rule) {
    if (rule != StreamOrderRule.VersionFirst) {
      return _bySequenceFirst(events, originSequence, originVersion, id, place);
    }
    List<T> backbone = [.. events
      .Where(e => originVersion(e) is > 0)
      .OrderBy(e => originVersion(e)!.Value)
      .ThenBy(e => id(e).ToString("D"), StringComparer.Ordinal)];
    if (backbone.Count == 0) {
      return _bySequenceFirst(events, originSequence, originVersion, id, place);
    }
    var others = _bySequenceFirst([.. events.Where(e => originVersion(e) is not > 0)], originSequence, static _ => null, id, place);
    return others.Count == 0 ? backbone : _dealtAmongTheBackbone(backbone, others, originSequence, id, place);
  }

  // Rule 2: each event without a version, in the order they have among themselves, just before the first backbone event
  // it precedes: by the commit sequences when both carry one, by id otherwise; after the backbone when it precedes none.
  // #3216: an event with no position at all is compared by the id it is placed by (its composite's, for a composite's child).
  private static List<T> _dealtAmongTheBackbone<T>(
      List<T> backbone, List<T> others, Func<T, long> originSequence, Func<T, Guid> id, Func<T, Guid> place) {
    var (maxSequence, maxIdWithoutSequence, maxId) = _backboneMaxima(backbone, originSequence, id);
    var places = new List<T>?[backbone.Count + 1];
    foreach (var item in others) {
      var text = id(item).ToString("D");
      var sequence = originSequence(item);
      var placeText = sequence > 0 ? text : place(item).ToString("D");
      var at = sequence > 0
        ? Math.Min(
            _firstAbove(maxSequence, m => m > sequence),
            _firstAbove(maxIdWithoutSequence, m => string.CompareOrdinal(m, text) > 0))
        : _firstAbove(maxId, m => string.CompareOrdinal(m, placeText) > 0);
      (places[at] ??= []).Add(item);
    }
    var ordered = new List<T>(backbone.Count + others.Count);
    for (var i = 0; i <= backbone.Count; i++) {
      ordered.AddRange(places[i] ?? []);
      if (i < backbone.Count) {
        ordered.Add(backbone[i]);
      }
    }
    return ordered;
  }

  // Running maxima over the backbone, in its order: its commit sequences, the ids of its events without one, and every
  // id. A null running maximum (none yet) compares below every id (CompareOrdinal).
  private static (long[] Sequence, string?[] IdWithoutSequence, string?[] Id) _backboneMaxima<T>(
      List<T> backbone, Func<T, long> originSequence, Func<T, Guid> id) {
    var maxSequence = new long[backbone.Count];
    var maxIdWithoutSequence = new string?[backbone.Count];
    var maxId = new string?[backbone.Count];
    var runningSequence = long.MinValue;
    string? runningIdWithoutSequence = null;
    string? runningId = null;
    for (var i = 0; i < backbone.Count; i++) {
      var text = id(backbone[i]).ToString("D");
      if (originSequence(backbone[i]) > 0) {
        runningSequence = Math.Max(runningSequence, originSequence(backbone[i]));
      } else {
        runningIdWithoutSequence = _later(runningIdWithoutSequence, text);
      }
      runningId = _later(runningId, text);
      maxSequence[i] = runningSequence;
      maxIdWithoutSequence[i] = runningIdWithoutSequence;
      maxId[i] = runningId;
    }
    return (maxSequence, maxIdWithoutSequence, maxId);
  }

  /// <summary>
  /// One origin's events by rule 1 (#2257, #2379, #2800), and the order rule 2 keeps for the events without a version.
  /// The precedence is the origin's commit sequence, then its stream version, then the id:
  /// <list type="bullet">
  /// <item><description>the events with a commit sequence by it, ties broken on the id's canonical text;</description></item>
  /// <item><description>an event without one goes before the first of them (in that order) it precedes: by version when
  /// both carry one (an event published before its stamp), by id otherwise (history from before versions, an older
  /// producer, a redelivery that lost its position), and after them all when it precedes none;</description></item>
  /// <item><description>events placed before the same one go those without a version first (they are older history),
  /// then by version, then by id.</description></item>
  /// </list>
  /// </summary>
  /// <param name="events">The events of one origin.</param>
  /// <param name="originSequence">An event's commit sequence at the origin.</param>
  /// <param name="originVersion">An event's stream version at the origin.</param>
  /// <param name="id">An event's id.</param>
  /// <param name="place">The id an event without a position is placed by (#3216): its composite's, for a composite's child.
  /// Events placed before the same one break a tie by it, then by their own id.</param>
  /// <returns>The same events in the origin's order.</returns>
  private static List<T> _bySequenceFirst<T>(
      List<T> events, Func<T, long> originSequence, Func<T, long?> originVersion, Func<T, Guid> id, Func<T, Guid> place) {
    var positioned = new List<T>();
    var unpositioned = new List<T>();
    foreach (var item in events) {
      (originSequence(item) > 0 ? positioned : unpositioned).Add(item);
    }
    string tieBreak(T item) => id(item).ToString("D");
    long? versionOf(T item) => originVersion(item) is > 0 and var v ? v : null;
    positioned = [.. positioned.OrderBy(originSequence).ThenBy(tieBreak, StringComparer.Ordinal)];

    var (maxVersion, maxIdWithoutVersion, maxId) = _runningMaxima(positioned, versionOf, tieBreak);

    // A null running maximum (no positioned event without a version yet) compares below every id (CompareOrdinal).
    int keyOf(T item, string placeText) {
      var text = tieBreak(item);
      if (versionOf(item) is { } version) {
        return Math.Min(
          _firstAbove(maxVersion, v => v > version),
          _firstAbove(maxIdWithoutVersion, m => string.CompareOrdinal(m, text) > 0));
      }
      return _firstAbove(maxId, m => string.CompareOrdinal(m, placeText) > 0);
    }

    var keyed = new List<(int Key, bool Positioned, bool Versioned, long Version, string Place, string Id, T Item)>(
      positioned.Count + unpositioned.Count);
    for (var i = 0; i < positioned.Count; i++) {
      var text = tieBreak(positioned[i]);
      keyed.Add((i, true, false, 0, text, text, positioned[i]));
    }
    foreach (var item in unpositioned) {
      var version = versionOf(item);
      var placeText = place(item).ToString("D");
      keyed.Add((keyOf(item, placeText), false, version.HasValue, version.GetValueOrDefault(), placeText, tieBreak(item), item));
    }
    return [.. keyed
      .OrderBy(k => k.Key)
      .ThenBy(k => k.Positioned)
      .ThenBy(k => k.Versioned)
      .ThenBy(k => k.Version)
      .ThenBy(k => k.Place, StringComparer.Ordinal)
      .ThenBy(k => k.Id, StringComparer.Ordinal)
      .Select(k => k.Item)];
  }

  // Running maxima over the positioned events in their order: the first one an unpositioned event precedes is found by a
  // binary search on a running maximum, never by comparing every pair.
  private static (long[] Version, string?[] IdWithoutVersion, string?[] Id) _runningMaxima<T>(
      List<T> positioned, Func<T, long?> versionOf, Func<T, string> tieBreak) {
    var maxVersion = new long[positioned.Count];
    var maxIdWithoutVersion = new string?[positioned.Count];
    var maxId = new string?[positioned.Count];
    var runningVersion = long.MinValue;
    string? runningUnversionedId = null;
    string? runningId = null;
    for (var i = 0; i < positioned.Count; i++) {
      var text = tieBreak(positioned[i]);
      if (versionOf(positioned[i]) is { } version) {
        runningVersion = Math.Max(runningVersion, version);
      } else {
        runningUnversionedId = _later(runningUnversionedId, text);
      }
      runningId = _later(runningId, text);
      maxVersion[i] = runningVersion;
      maxIdWithoutVersion[i] = runningUnversionedId;
      maxId[i] = runningId;
    }
    return (maxVersion, maxIdWithoutVersion, maxId);
  }

  private static string _later(string? held, string next) =>
    held is null || string.CompareOrdinal(next, held) > 0 ? next : held;

  // The first index whose running maximum passes the test (a running maximum only grows, so once it passes it stays
  // passed); the length when none does.
  private static int _firstAbove<TValue>(TValue[] runningMaximum, Func<TValue, bool> passes) {
    int low = 0, high = runningMaximum.Length;
    while (low < high) {
      var mid = low + ((high - low) / 2);
      if (passes(runningMaximum[mid])) {
        high = mid;
      } else {
        low = mid + 1;
      }
    }
    return low;
  }

  /// <summary>The id's canonical text: the tie-break of every ordering here, and the order of an origin's unpositioned events.</summary>
  /// <param name="envelope">The event.</param>
  /// <returns>The event id as lowercase canonical text.</returns>
  internal static string TieBreak(MessageEnvelope<IEvent> envelope) => envelope.MessageId.Value.ToString("D");
}
