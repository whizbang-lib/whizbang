// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Which collectives a replay reads, and what it holds of them. The positions, the reach and the row's stamps say which
/// can fold into the row before any payload is read (#3028 bounds, row 4), so a replay of a stamped tenant reads the ones
/// its row's stamps name, not the tenant's; and what it reads, the process's replays hold one copy of between them
/// (<see cref="CollectiveReplayEvents"/>).
/// </summary>
public sealed partial class CollectiveReplayApplier {
  private static readonly Dictionary<Guid, CollectiveApplyReach> _noReach = [];

  /// <summary>What a replay read of the collectives <see cref="Ids"/> names before it read their payloads.</summary>
  /// <param name="Ids">The collectives asked about.</param>
  /// <param name="Reach">How far the live sink applied each.</param>
  /// <param name="Stamping">The row's stamps, and which of their applies are stamped.</param>
  private sealed record AskedAbout(
    HashSet<Guid> Ids, IReadOnlyDictionary<Guid, CollectiveApplyReach> Reach, CollectiveStampRead Stamping);

  /// <summary>
  /// Asks about the hot collectives a replay of <paramref name="start"/>'s row follows, before it reads one. Null when the
  /// driver keeps no stamps or the caller names no row, so nothing says which it can do without. The reach is read first:
  /// an apply that completes between the two is then still queued by its reach, or stamped, and never folds by the rule
  /// before stamping.
  /// </summary>
  private async Task<AskedAbout?> _askAboutAsync(
      Type modelType, CollectiveReplayStart start, List<CollectivePosition> followed, CancellationToken cancellationToken) {
    if (_stamps is null || start.RowId is null) {
      return null;
    }
    var ids = followed.Select(static p => p.EventId).ToHashSet();
    var reach = await _reachOfAsync([.. ids], cancellationToken).ConfigureAwait(false);
    return new AskedAbout(ids, reach, await _stampingOfAsync(modelType, start, [.. ids], cancellationToken).ConfigureAwait(false));
  }

  /// <summary>
  /// The hot streams the replay reads: all of <paramref name="hotStreams"/>, less those it can fold nothing of. A stream is
  /// left out when each of its collectives is stamped by every handler of the model, so only a stamp folds it, and none of
  /// the row's stamps names one. A stream whose first event is not listed is read, since collectives archived in front of
  /// its hot ones have no position; and every stream is, where an upcaster makes a stored type another of the model's,
  /// whose handlers the stored type does not say.
  /// </summary>
  private List<Guid> _streamsToRead(
      Type modelType, List<Type> collectiveTypes, List<string> typeNames, List<CollectivePosition> positions, List<Guid> hotStreams,
      AskedAbout? asked) {
    if (asked is null || collectiveTypes.Exists(t => _services.GetService<MessageUpcasterPipeline>()?.ExtraInputTypesFor([t]).Count > 0)) {
      return hotStreams;
    }
    var keysOf = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    for (var i = 0; i < typeNames.Count; i++) {
      keysOf[typeNames[i]] = _modelEntryKeys(modelType, collectiveTypes[i]);
    }
    var named = asked.Stamping.Stamps.Select(static s => s.CollectiveId).ToHashSet();
    var folds = positions
      .Where(p => asked.Ids.Contains(p.EventId)
        && (named.Contains(p.EventId) || !keysOf[p.EventType].TrueForAll(k => asked.Stamping.StampedApplies.Contains((p.EventId, k)))))
      .Select(static p => p.StreamId)
      .ToHashSet();
    var whole = positions.Where(static p => p.Version == 1).Select(static p => p.StreamId).ToHashSet();
    return hotStreams.FindAll(s => folds.Contains(s) || !whole.Contains(s));
  }

  /// <summary>
  /// Keeps, with each collective read, what the replay knows of its applies, and returns what it knows of stamping. A
  /// collective not <paramref name="asked"/> about before the read (an archived one, or one appended to its key's stream
  /// since) is asked about now, its reach first.
  /// </summary>
  private async Task<CollectiveStampRead> _rememberWhatIsKnownAsync(
      Type modelType, CollectiveReplayStart start, AskedAbout? asked, List<MessageEnvelope<IEvent>> collectives,
      CancellationToken cancellationToken) {
    var isAsked = collectives.ToLookup(c => asked?.Ids.Contains(c.MessageId.Value) == true);
    List<MessageEnvelope<IEvent>> others = [.. isAsked[false]];
    _rememberReach([.. isAsked[true]], asked?.Reach ?? _noReach);
    var stamping = asked?.Stamping ?? CollectiveStampRead.None;
    if (others.Count > 0) {
      List<Guid> ids = [.. others.Select(static c => c.MessageId.Value)];
      _rememberReach(others, await _reachOfAsync(ids, cancellationToken).ConfigureAwait(false));
      if (asked is not null) {
        // The row's stamps are the first read's: one written since moved the row's version, so this replay's write is
        // refused and it starts again (#1863).
        var stamped = (await _stampingOfAsync(modelType, start, ids, cancellationToken).ConfigureAwait(false)).StampedApplies;
        stamping = stamping with { StampedApplies = new HashSet<(Guid, string)>([.. stamping.StampedApplies, .. stamped]) };
      }
    }
    _rememberStamping(modelType, collectives, stamping);
    return stamping;
  }

  /// <summary>How far the live sink applied each of <paramref name="collectiveIds"/> (#1970); none without a database.</summary>
  private async Task<IReadOnlyDictionary<Guid, CollectiveApplyReach>> _reachOfAsync(
      List<Guid> collectiveIds, CancellationToken cancellationToken) =>
    _reach is null || collectiveIds.Count == 0 ? _noReach : await _reach(collectiveIds, cancellationToken).ConfigureAwait(false);

  /// <summary>
  /// Keeps each collective's reach with the event the replay folds, so <see cref="ApplyInMemory"/> folds each handler's
  /// apply only into the rows it reached (#1970).
  /// </summary>
  private void _rememberReach(List<MessageEnvelope<IEvent>> collectives, IReadOnlyDictionary<Guid, CollectiveApplyReach> reaches) {
    foreach (var collective in collectives) {
      // An earlier replay of this applier may have held the same copy, so what it read of it goes when this one reads none.
      if (reaches.TryGetValue(collective.MessageId.Value, out var reach)) {
        _reaches.AddOrUpdate(collective.Payload, reach);
      } else {
        _reaches.Remove(collective.Payload);
      }
    }
  }

  /// <summary>What <paramref name="start"/>'s row and the collectives <paramref name="ids"/> names say about stamping (#3028).</summary>
  private async Task<CollectiveStampRead> _stampingOfAsync(
      Type modelType, CollectiveReplayStart start, IReadOnlyList<Guid> ids, CancellationToken cancellationToken) {
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    var read = await _stamps!(
      new CollectiveStampQuery(model, start.RowId, start.StampMark, ids, start.PerspectiveName), cancellationToken).ConfigureAwait(false);
    // #3028 D5: the applies the legacy settling pass settles leave the rule before stamping; the pass decides each again at
    // its commit-order cut instead, as a stamped apply's marker.
    if (CollectiveRedecisionScope.For(model) is { Legacy: true } legacy) {
      var settled = new HashSet<(Guid CollectiveId, string EntryKey)>(read.StampedApplies);
      settled.UnionWith(legacy.Applies.Values.Select(static t => (t.CollectiveId, t.EntryKey)));
      read = read with { StampedApplies = settled };
    }
    return read;
  }

  /// <summary>Keeps with each collective which of its handlers' applies are stamped, and whether the sink will stamp it.</summary>
  private void _rememberStamping(Type modelType, List<MessageEnvelope<IEvent>> collectives, CollectiveStampRead stamping) {
    foreach (var collective in collectives) {
      var keys = _modelEntryKeys(modelType, collective.Payload.GetType());
      var stamped = keys.Where(k => stamping.StampedApplies.Contains((collective.MessageId.Value, k))).ToHashSet(StringComparer.Ordinal);
      // As with the reach: what an earlier replay of this applier read of the same copy goes when this one reads none.
      if (stamped.Count > 0) {
        _stampedEntries.AddOrUpdate(collective.Payload, stamped);
      } else {
        _stampedEntries.Remove(collective.Payload);
      }
      // Stamping in force and no apply of this model recorded before it: when the sink applies it, it stamps.
      _reaches.TryGetValue(collective.Payload, out var reach);
      if (stamping.StampingInForce && keys.All(k => stamped.Contains(k) || reach?.Records(k) != true)) {
        _stampsWhenApplied.AddOrUpdate(collective.Payload, collective.Payload);
      } else {
        _stampsWhenApplied.Remove(collective.Payload);
      }
    }
  }

  /// <summary>
  /// Reads the collectives of <paramref name="streamIds"/> the start follows, stream by stream: each batch in this replay's
  /// turn, and each collective from the one copy the process's replays of the model hold (<see cref="CollectiveReplayEvents"/>).
  /// </summary>
  private async Task<List<List<MessageEnvelope<IEvent>>>> _readCollectivesAsync(
      Type modelType, List<Guid> streamIds, List<Type> collectiveTypes, Func<MessageEnvelope<IEvent>, bool> follows,
      HashSet<Guid>? read, CancellationToken cancellationToken) {
    var byStream = new List<List<MessageEnvelope<IEvent>>>();
    if (streamIds.Count == 0) {
      return byStream;
    }
    // #3028 D12: collective streams are read through the archive whatever a rebuild chose for its rows' archived data.
    var choice = RebuildArchivedDataAccessor.Current;
    RebuildArchivedDataAccessor.Current = RebuildArchivedData.IncludeAll;
    try {
      await (_events is null
        ? readAsync(streamIds)
        : _events.ReadInTurnAsync(streamIds, readAsync, cancellationToken)).ConfigureAwait(false);
    } finally {
      RebuildArchivedDataAccessor.Current = choice;
    }
    return byStream;

    async Task readAsync(IReadOnlyList<Guid> streams) {
      var from = byStream.Count;
      await _readEachAsync(streams, collectiveTypes, follows, byStream, read, cancellationToken).ConfigureAwait(false);
      foreach (var collective in byStream.Skip(from).SelectMany(static c => c)) {
        _share(modelType, collective);
      }
    }
  }

  /// <summary>
  /// As <see cref="_readCollectivesAsync"/>, for a row of a rebuild batch: a stream an earlier row of the batch read, and
  /// the store still lists as it did then, is folded from that read (<see cref="CollectiveReplayKept"/>).
  /// </summary>
  private async Task<List<List<MessageEnvelope<IEvent>>>> _readForBatchAsync(
      Type modelType, List<Guid> streamIds, List<Type> collectiveTypes, List<CollectivePosition> positions,
      Func<MessageEnvelope<IEvent>, bool> follows, HashSet<Guid> read, CancellationToken cancellationToken) {
    if (CollectiveReplayBatch.Current is not { } batch || _events is null) {
      return await _readCollectivesAsync(modelType, streamIds, collectiveTypes, follows, read, cancellationToken).ConfigureAwait(false);
    }
    var kept = (CollectiveReplayKept)(batch.Kept ??= new CollectiveReplayKept(_defaults.MaxReplayCollectivesKept));
    var listed = positions.GroupBy(static p => p.StreamId).ToDictionary(static g => g.Key, static g => g.OrderBy(static p => p.Version).ToList());
    var byStream = new Dictionary<Guid, List<MessageEnvelope<IEvent>>>(streamIds.Count);
    foreach (var stream in streamIds) {
      if (listed.TryGetValue(stream, out var at) && kept.Take(modelType, stream, at) is { } taken) {
        byStream[stream] = taken.FindAll(follows.Invoke);
        _metrics?.CollectiveReplayEvents.Add(taken.Count, _sharedTag);
      }
    }
    var unread = streamIds.FindAll(s => !byStream.ContainsKey(s));
    var fresh = await _readCollectivesAsync(modelType, unread, collectiveTypes, follows, read, cancellationToken).ConfigureAwait(false);
    for (var i = 0; i < unread.Count; i++) {
      byStream[unread[i]] = fresh[i];
      if (listed.TryGetValue(unread[i], out var at) && fresh[i].TrueForAll(c => _events.SharesPayload(modelType, c.MessageId.Value))) {
        kept.Keep(modelType, unread[i], at, fresh[i]);
      }
    }
    // The batch's rows fold these in turn, so the compiled specs of all of them are kept, within the same bound (#3048).
    var handlers = _entries.Where(e => e.ModelType == modelType).GroupBy(static e => e.EventType).Max(static g => g.Count());
    var applies = byStream.Values.Sum(static c => (long)c.Count) * handlers;
    _specs?.GrowTo((int)Math.Min(applies, _defaults.MaxReplayCollectivesKept));
    return streamIds.ConvertAll(s => byStream[s]);
  }

  /// <summary>Takes the copy another replay holds of <paramref name="collective"/>, or leaves this one for the next, and counts which.</summary>
  private void _share(Type modelType, MessageEnvelope<IEvent> collective) {
    var shared = _events?.Share(modelType, collective, payload => _sharesValues(modelType, collective.MessageId.Value, payload)) == true;
    _metrics?.CollectiveReplayEvents.Add(1, shared ? _sharedTag : _ownTag);
  }

  /// <summary>
  /// Whether rows may fold <paramref name="payload"/> from one copy (#3055): every handler of it for the model sets only
  /// immutable values. No, when an executor or a handler cannot say: a handler that throws fails the fold of a row it
  /// reaches, as it always did, and never the read of a row it does not.
  /// </summary>
  private bool _sharesValues(Type modelType, Guid collectiveId, IEvent payload) {
    var eventType = payload.GetType();
    try {
      return _resolveExecutor(modelType) is ICompilingCollectiveInMemoryExecutor executor
        && _entries.Where(e => e.ModelType == modelType && e.EventType == eventType).All(e => executor.SharesValues(
          e.Invoker(_services.GetRequiredService(e.HandlerType), (ICollectiveEvent)payload, NoReplayQuery.Instance)));
    } catch (Exception ex) {
      LogSharingNotDecided(_logger, ex, collectiveId, modelType);
      return false;
    }
  }

  private async Task _readEachAsync(
      IReadOnlyList<Guid> streamIds, List<Type> collectiveTypes, Func<MessageEnvelope<IEvent>, bool> follows,
      List<List<MessageEnvelope<IEvent>>> byStream, HashSet<Guid>? read, CancellationToken cancellationToken) {
    // Every collective read, before the start filters it: what the replay can read, whether or not it folds it (#3031).
    bool seen(MessageEnvelope<IEvent> e) {
      read?.Add(e.MessageId.Value);
      return true;
    }
    // #2936: the streams are read together, one round trip for a batch of them, where the store reads in batches.
    var batch = await _eventStore.ReadPolymorphicManyAsync(
      [.. streamIds.Select(static id => (id, (Guid?)null))], collectiveTypes, cancellationToken).ConfigureAwait(false);
    foreach (var streamId in streamIds) {
      var collectives = new List<MessageEnvelope<IEvent>>();
      if (batch is not null) {
        // The batch maps every stream it was asked for, an empty one to an empty list.
        collectives.AddRange(batch[streamId].Where(e => e.Payload is ICollectiveEvent).Where(seen).Where(follows));
      } else {
        await foreach (var envelope in _eventStore
            .ReadPolymorphicAsync(streamId, null, collectiveTypes, cancellationToken)
            .Where(e => e.Payload is ICollectiveEvent)
            .Where(seen)
            .Where(follows)
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false)) {
          collectives.Add(envelope);
        }
      }
      byStream.Add(collectives);
    }
  }
}
