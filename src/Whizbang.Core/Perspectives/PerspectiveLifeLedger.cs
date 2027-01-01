// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The records of one stream a fold touches, and where it leaves each (#3063): the one live record, and the deleted
/// records the fold closed or reopened. Shared by the live fold and the replay, so both write the same records.
/// </summary>
/// <remarks>
/// <para>
/// A record is followed from the key it had when the fold read it (the live record's sentinel, the most recent deleted
/// record's deleting event, or none for a record the fold creates) to the key the fold leaves it at. A delete moves the
/// current live record to its deleting event's id; an undelete moves the current deleted record back to the sentinel; a
/// new life is a new record. The fold's model is the current record's; a record the fold closed keeps the model it was
/// deleted with.
/// </para>
/// <para>
/// The writes are ordered so that the record that held the sentinel when the fold read it is written first: it is the
/// only one another record can take the sentinel from.
/// </para>
/// </remarks>
/// <typeparam name="TModel">The read model.</typeparam>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRunnerTests.cs</tests>
internal sealed class PerspectiveLifeLedger<TModel> where TModel : class {
  private readonly List<Record> _records = [];
  private Record _current;

  private PerspectiveLifeLedger(Record start) {
    _records.Add(start);
    _current = start;
  }

  /// <summary>A fold that read the stream's live record (<paramref name="exists"/>), or found no record at all.</summary>
  /// <param name="exists">Whether the live record is stored.</param>
  /// <returns>The ledger.</returns>
  public static PerspectiveLifeLedger<TModel> Live(bool exists) =>
    new(new Record(exists ? PerspectiveLives.LiveKey : null, PerspectiveLives.LiveKey, null));

  /// <summary>A fold that read the stream's most recent deleted record, the stream having no live one.</summary>
  /// <param name="deletedId">The deleted record's key.</param>
  /// <param name="deletedAt">When it was deleted.</param>
  /// <param name="model">Its model.</param>
  /// <returns>The ledger.</returns>
  public static PerspectiveLifeLedger<TModel> Deleted(Guid deletedId, DateTimeOffset deletedAt, TModel model, Guid? lifeId = null) =>
    new(new Record(deletedId, deletedId, deletedAt) { Model = model, LifeId = lifeId });

  /// <summary>Whether the current record is deleted: an event that does not undelete or start a new life is skipped.</summary>
  public bool IsDeleted => _current.Key != PerspectiveLives.LiveKey;

  /// <summary>Whether any record changed life: the batch's write is the ledger's, not a plain write of the live record.</summary>
  public bool Changed => _records.Count > 1 || _current.StartKey != _current.Key;

  /// <summary>The current deleted record's model: the state an undelete continues from.</summary>
  public TModel? DeletedModel => IsDeleted ? _current.Model : null;

  /// <summary>The life of the current record (#3028): the id of the event that started it, or null when not known.</summary>
  public Guid? CurrentLifeId => _current.LifeId;

  /// <summary>
  /// Deletes the current live record at <paramref name="deleting"/>: it moves to the event's id, dated at the event's
  /// business time, holding <paramref name="model"/>.
  /// </summary>
  /// <param name="deleting">The event whose Apply deleted it.</param>
  /// <param name="deletedAt">The event's business time.</param>
  /// <param name="model">The record's final state.</param>
  /// <param name="processed">The events the fold has processed so far, the deleting one included.</param>
  /// <param name="lifeId">The life of the record it deletes (#3028), which the deleted record keeps.</param>
  public void Delete(
      MessageEnvelope<IEvent> deleting, DateTimeOffset deletedAt, TModel model, IReadOnlyList<MessageEnvelope<IEvent>> processed,
      Guid lifeId) {
    _current.LifeId = lifeId;
    _current.Key = deleting.MessageId.Value;
    _current.DeletedAt = deletedAt;
    _current.Model = model;
    _current.Closing = deleting;
    _current.Folded = _since(processed, _current.FirstIndex);
  }

  /// <summary>Undeletes the current deleted record: it moves back to the sentinel, and folding continues from it.</summary>
  public void Undelete(MessageEnvelope<IEvent> undeleting) {
    _current.Key = PerspectiveLives.LiveKey;
    _current.DeletedAt = null;
    _current.Closing = null;
    _current.Reopening = undeleting;
  }

  /// <summary>Starts a new life: a new live record beside the deleted ones.</summary>
  /// <param name="firstIndex">The index, among the events the fold processes, of the event that starts it.</param>
  public void NewLife(int firstIndex, Guid? lifeId = null) {
    var next = new Record(null, PerspectiveLives.LiveKey, null) { FirstIndex = firstIndex, LifeId = lifeId };
    _records.Add(next);
    _current = next;
  }

  /// <summary>
  /// The records to write, the one that held the sentinel when the fold read it first. Each names the life write it
  /// makes, whether it is the current record (written with the fold's model and position) or a closed one (written with
  /// the model it was deleted with, at its deleting event), and its own events for the date of a record it inserts.
  /// A record whose key did not change and that is not the current one is not written; nor is the current record when
  /// it started deleted and stayed so.
  /// </summary>
  /// <param name="processed">Every event the fold processed, for the date of the live record when the write inserts it.</param>
  /// <returns>The writes, in the order they are made.</returns>
  public IReadOnlyList<PerspectiveLifeRecordWrite<TModel>> Writes(IReadOnlyList<MessageEnvelope<IEvent>> processed) {
    var writes = new List<PerspectiveLifeRecordWrite<TModel>>(_records.Count);
    foreach (var record in _records.OrderBy(r => r.StartKey == PerspectiveLives.LiveKey ? 0 : 1)) {
      if (record.StartKey == record.Key && record.Key != PerspectiveLives.LiveKey) {
        continue;
      }
      var isLive = record.Key == PerspectiveLives.LiveKey;
      writes.Add(new PerspectiveLifeRecordWrite<TModel>(
        new PerspectiveLifeWrite(record.StartKey, record.Key, record.DeletedAt),
        isLive,
        isLive ? null : record.Model,
        record.Closing,
        isLive ? _since(processed, record.FirstIndex) : record.Folded) { LifeId = record.LifeId, Reopening = isLive ? record.Reopening : null });
    }
    return writes;
  }

  private static MessageEnvelope<IEvent>[] _since(IReadOnlyList<MessageEnvelope<IEvent>> processed, int first) {
    var folded = new MessageEnvelope<IEvent>[Math.Max(0, processed.Count - first)];
    for (var i = 0; i < folded.Length; i++) {
      folded[i] = processed[first + i];
    }
    return folded;
  }

  private sealed class Record(Guid? startKey, Guid key, DateTimeOffset? deletedAt) {
    public Guid? StartKey { get; } = startKey;
    public Guid Key { get; set; } = key;
    public DateTimeOffset? DeletedAt { get; set; } = deletedAt;
    public TModel? Model { get; set; }
    public MessageEnvelope<IEvent>? Closing { get; set; }
    public IReadOnlyList<MessageEnvelope<IEvent>> Folded { get; set; } = [];
    public int FirstIndex { get; init; }
    public Guid? LifeId { get; set; }
    // #3028 A.7: the event that undeleted the record, its return point.
    public MessageEnvelope<IEvent>? Reopening { get; set; }
  }
}

/// <summary>One record write a <see cref="PerspectiveLifeLedger{TModel}"/> asks for.</summary>
/// <typeparam name="TModel">The read model.</typeparam>
/// <param name="Life">Where the record starts and ends.</param>
/// <param name="IsLive">Whether it is the live record the fold ends with, written with the fold's model and position.</param>
/// <param name="Model">The model a closed record was deleted with; null for the live record, which takes the fold's.</param>
/// <param name="Closing">The event that deleted a closed record, whose position the record is written at.</param>
/// <param name="Folded">The events folded into a closed record in this fold.</param>
internal sealed record PerspectiveLifeRecordWrite<TModel>(
  PerspectiveLifeWrite Life,
  bool IsLive,
  TModel? Model,
  MessageEnvelope<IEvent>? Closing,
  IReadOnlyList<MessageEnvelope<IEvent>> Folded) where TModel : class {
  /// <summary>The record's life (#3028): the id of the event that started it, or null when not known.</summary>
  public Guid? LifeId { get; init; }

  /// <summary>The event that undeleted the live record in this fold, its return point (#3028 A.7); null when none did.</summary>
  public MessageEnvelope<IEvent>? Reopening { get; init; }
}
