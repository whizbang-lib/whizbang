// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The last of a stream's events in the order a replay folds them (<see cref="ReplayEventOrder"/>), found while the events
/// are read, keeping only the candidates instead of every event (#1869). An overwrite-only perspective's rewind applies
/// only that event, so it never needs the rest in memory.
/// </summary>
/// <remarks>
/// <see cref="ReplayEventOrder"/> picks one ordering per batch from what the whole batch can prove (origin order for a
/// single-origin stream, else stream order, else commit order, else id order), and the choice is known only once every
/// event has been seen. So the last event under each ordering is kept as the events pass, and the ordering is chosen at
/// the end exactly as <see cref="ReplayEventOrder.Order"/> chooses it. Ties break as that sort breaks them: on the id's
/// canonical text, then the later event read.
/// <para>
/// Under <see cref="StreamOrderRule.VersionFirst"/> (#2994) a single-origin stream's last event is its event with the
/// highest origin stream version, once every event without a version precedes a versioned one. A stream with no versions
/// keeps rule 1's answer. Where an event without a version may follow the versioned ones, the last event depends on the
/// whole stream, which is not kept: <see cref="Last"/> is then null and the caller folds the stream in full.
/// </para>
/// </remarks>
/// <param name="rule">The stream order rule in force (<see cref="IStreamOrderRuleSource"/>).</param>
/// <param name="alsoTrack">
/// Events to find the last of too, in the same ordering (<see cref="LastMatching"/>); null tracks none.
/// </param>
/// <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/LastInReplayOrderTests.cs</tests>
public sealed class LastInReplayOrder(StreamOrderRule rule, Func<MessageEnvelope<IEvent>, bool>? alsoTrack = null) {
  private readonly Candidates _last = new();
  private readonly Candidates _lastMatching = new();
  private Guid _origin;
  private bool _singleOrigin = true;
  private bool _allVersioned = true;
  private bool _allStamped = true;
  private readonly StreamOrderRule _rule = rule;

  /// <summary>How many events were offered.</summary>
  /// <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/LastInReplayOrderTests.cs:NothingOffered_HasNoLastEventAsync</tests>
  public int Count { get; private set; }

  /// <summary>
  /// The last event in replay order; null when none was offered, or when the events kept cannot say which is last
  /// (rule 2, an event without a version that may follow the versioned ones).
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/LastInReplayOrderTests.cs:Last_IsTheEventAFullReplayFoldsLastAsync</tests>
  public MessageEnvelope<IEvent>? Last => _last.Pick(this);

  /// <summary>The last event in replay order that the constructor's filter matched; null when none did.</summary>
  /// <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/LastInReplayOrderTests.cs:LastMatching_IsTheLastMatchingEventInReplayOrderAsync</tests>
  public MessageEnvelope<IEvent>? LastMatching => _lastMatching.Pick(this);

  /// <summary>Takes the next event read.</summary>
  /// <param name="envelope">The event.</param>
  /// <docs>fundamentals/perspectives/rewind#overwrite-only</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/LastInReplayOrderTests.cs:Last_IsTheEventAFullReplayFoldsLastAsync</tests>
  public void Offer(MessageEnvelope<IEvent> envelope) {
    ArgumentNullException.ThrowIfNull(envelope);
    if (Count == 0) {
      _origin = envelope.SourceServiceId;
    }
    // #2379: an event of the origin with no origin position is still the origin's, placed among its events by its id.
    _singleOrigin &= _origin != Guid.Empty && envelope.SourceServiceId == _origin;
    _allVersioned &= envelope.LocalStreamVersion.HasValue;
    _allStamped &= envelope.LocalCommitSequence.HasValue;
    _last.Offer(envelope);
    if (alsoTrack?.Invoke(envelope) == true) {
      _lastMatching.Offer(envelope);
    }
    Count++;
  }

  /// <summary>The last event under each ordering <see cref="ReplayEventOrder"/> can choose.</summary>
  private sealed class Candidates {
    private MessageEnvelope<IEvent>? _byOrigin;
    private MessageEnvelope<IEvent>? _unversionedById;
    // #2800: the unpositioned events that carry an origin version and that no other such event follows in both version
    // and id. Whichever thresholds the positioned events set, the last event after them all is among these.
    private readonly List<MessageEnvelope<IEvent>> _versionedFrontier = [];
    private long? _maxPositionedVersion;
    private string? _maxPositionedId;
    private string? _maxPositionedIdWithoutVersion;
    private MessageEnvelope<IEvent>? _byVersion;
    private MessageEnvelope<IEvent>? _byCommit;
    private MessageEnvelope<IEvent>? _byId;
    // #2994 (rule 2): the versioned event last in version order, and what places the events without a version against
    // the versioned ones.
    private MessageEnvelope<IEvent>? _lastVersioned;
    private long? _maxVersionedSequence;
    private string? _maxVersionedId;
    private long? _maxUnversionedSequence;
    private string? _maxUnversionedIdWithoutSequence;

    public void Offer(MessageEnvelope<IEvent> envelope) {
      _offerByVersionFirst(envelope);
      // A later event wins a tie, as the stable sort leaves it last.
      if (envelope.SourceCommitSequence > 0) {
        _offerPositioned(envelope);
      } else if (_originVersion(envelope) is { } version) {
        _offerVersioned(envelope, version);
      } else {
        _unversionedById = _atLeast(envelope, _unversionedById, static _ => 0) ? envelope : _unversionedById;
      }
      _byVersion = _atLeast(envelope, _byVersion, static e => e.LocalStreamVersion.GetValueOrDefault()) ? envelope : _byVersion;
      _byCommit = _atLeast(envelope, _byCommit, static e => e.LocalCommitSequence.GetValueOrDefault()) ? envelope : _byCommit;
      // The replay's one id fallback, by the id's canonical text (the order Postgres gives a uuid), as ReplayEventOrder.
      _byId = _byId is null
        || string.CompareOrdinal(envelope.MessageId.Value.ToString("D"), _byId.MessageId.Value.ToString("D")) >= 0
        ? envelope : _byId;
    }

    public MessageEnvelope<IEvent>? Pick(LastInReplayOrder order) {
      if (order._singleOrigin) {
        return order._rule == StreamOrderRule.VersionFirst ? _lastOfTheOriginByVersionFirst() : _lastOfTheOrigin();
      }
      if (order._allVersioned) {
        return _byVersion;
      }
      return order._allStamped ? _byCommit : _byId;
    }

    private void _offerByVersionFirst(MessageEnvelope<IEvent> envelope) {
      var id = ReplayEventOrder.TieBreak(envelope);
      var sequence = envelope.SourceCommitSequence;
      if (_originVersion(envelope) is not null) {
        _lastVersioned = _atLeast(envelope, _lastVersioned, static e => e.SourceStreamVersion.GetValueOrDefault()) ? envelope : _lastVersioned;
        _maxVersionedId = _later(_maxVersionedId, id);
        if (sequence > 0) {
          _maxVersionedSequence = Math.Max(_maxVersionedSequence ?? long.MinValue, sequence);
        }
      } else if (sequence > 0) {
        _maxUnversionedSequence = Math.Max(_maxUnversionedSequence ?? long.MinValue, sequence);
      } else {
        _maxUnversionedIdWithoutSequence = _later(_maxUnversionedIdWithoutSequence, id);
      }
    }

    // Rule 2 (ReplayEventOrder): the versioned events are the backbone, in version order, and an event without a version
    // goes before the first backbone event it precedes. The backbone's last event is the stream's last once every event
    // without a version precedes one: a sequenced one when a versioned event carries a higher sequence, an unsequenced one
    // when a versioned event's id sorts above its own. Otherwise the last event is decided by the whole stream: null.
    private MessageEnvelope<IEvent>? _lastOfTheOriginByVersionFirst() {
      if (_lastVersioned is null) {
        return _lastOfTheOrigin();
      }
      var sequencedPrecede = _maxUnversionedSequence is not { } sequence || _maxVersionedSequence > sequence;
      var unsequencedPrecede = _maxUnversionedIdWithoutSequence is not { } id || string.CompareOrdinal(_maxVersionedId, id) > 0;
      return sequencedPrecede && unsequencedPrecede ? _lastVersioned : null;
    }

    private void _offerPositioned(MessageEnvelope<IEvent> envelope) {
      _byOrigin = _atLeast(envelope, _byOrigin, static e => e.SourceCommitSequence) ? envelope : _byOrigin;
      var id = ReplayEventOrder.TieBreak(envelope);
      _maxPositionedId = _later(_maxPositionedId, id);
      if (_originVersion(envelope) is { } version) {
        _maxPositionedVersion = Math.Max(_maxPositionedVersion ?? long.MinValue, version);
      } else {
        _maxPositionedIdWithoutVersion = _later(_maxPositionedIdWithoutVersion, id);
      }
    }

    private void _offerVersioned(MessageEnvelope<IEvent> envelope, long version) {
      var id = ReplayEventOrder.TieBreak(envelope);
      if (_versionedFrontier.Any(f => _originVersion(f) >= version && string.CompareOrdinal(ReplayEventOrder.TieBreak(f), id) >= 0)) {
        return;
      }
      _versionedFrontier.RemoveAll(f => _originVersion(f) <= version && string.CompareOrdinal(ReplayEventOrder.TieBreak(f), id) <= 0);
      _versionedFrontier.Add(envelope);
    }

    // ReplayEventOrder places an origin's unpositioned event before the first positioned event it precedes (#2379, #2800),
    // so an unpositioned event is last only when it precedes none of them: a versioned one when no positioned version is
    // above its own and no positioned id without a version is above its id; one without a version when no positioned id
    // is above its id. Among those, a versioned event follows one without, the higher version last.
    private MessageEnvelope<IEvent>? _lastOfTheOrigin() {
      var lastVersioned = _versionedFrontier
        .Where(f => (_maxPositionedVersion is null || _originVersion(f) >= _maxPositionedVersion)
          && (_maxPositionedIdWithoutVersion is null
            || string.CompareOrdinal(ReplayEventOrder.TieBreak(f), _maxPositionedIdWithoutVersion) > 0))
        .OrderBy(static f => _originVersion(f))
        .ThenBy(ReplayEventOrder.TieBreak, StringComparer.Ordinal)
        .LastOrDefault();
      return lastVersioned ?? (_unversionedById is not null
          && (_maxPositionedId is null || string.CompareOrdinal(ReplayEventOrder.TieBreak(_unversionedById), _maxPositionedId) > 0)
        ? _unversionedById
        : _byOrigin);
    }

    private static long? _originVersion(MessageEnvelope<IEvent> envelope) =>
      envelope.SourceStreamVersion is > 0 and var version ? version : null;

    private static string _later(string? held, string next) =>
      held is null || string.CompareOrdinal(next, held) > 0 ? next : held;

    // The ordering ReplayEventOrder sorts by: the key, then the id's canonical text.
    private static bool _atLeast(MessageEnvelope<IEvent> envelope, MessageEnvelope<IEvent>? current, Func<MessageEnvelope<IEvent>, long> key) {
      if (current is null) {
        return true;
      }
      var byKey = key(envelope).CompareTo(key(current));
      return byKey > 0 || (byKey == 0 && string.CompareOrdinal(envelope.MessageId.Value.ToString("D"), current.MessageId.Value.ToString("D")) >= 0);
    }
  }
}
