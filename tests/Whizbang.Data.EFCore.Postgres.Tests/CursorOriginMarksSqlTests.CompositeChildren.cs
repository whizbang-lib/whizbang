// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3216: an ordinary composite's children are received with no origin position, and each id is derived from the
/// composite's (its first 80 bits, the child's ordinal, a hash). The stream's creating event, emitted by the same handling,
/// shares those 80 bits, so the first child's id sorts at random against it. The receive chain's straggler test and the one
/// SQL order of a received stream (<c>wh_received_stream_order</c>) must place a child where its composite was emitted,
/// never by its own id: a child received after the creating event its perspective applied is no straggler, and a replay
/// folds it after that event. Every id is built with the real derivations, the cause chosen so the first child's id sorts
/// below the creating event's.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
public partial class CursorOriginMarksSqlTests {
  private const string COMPOSITE_TYPE = "Whizbang.Tests.OriginMarksProbeComposite";

  /// <summary>
  /// The creating event (origin sequence 10, version 1) is received and applied; the composite's two children arrive
  /// after it, unpositioned, their first hop naming the composite. Neither is a straggler, under either rule and whatever
  /// the cursor's marks.
  /// </summary>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst, true)]
  [Arguments(StreamOrderRule.SequenceFirst, false)]
  [Arguments(StreamOrderRule.VersionFirst, true)]
  [Arguments(StreamOrderRule.VersionFirst, false)]
  public async Task CompositeChildrenReceivedAfterTheAppliedCreatingEvent_AreNoStragglers_WhateverTheirIdsAsync(
      StreamOrderRule rule, bool completeMarks) {
    await using var s = await _scenarioAsync();
    if (rule == StreamOrderRule.VersionFirst) {
      await s.RuleTwoAsync();
    }
    var h = s.HandlingWhoseFirstChildSortsBelowCreation();
    var created = await s.ReceiveAsync(h.Created, s.OriginA, 10, 1L);
    if (completeMarks) {
      await s.CompleteAsync(last: created, applied: [created]);
    } else {
      await s.CursorAsync(created);
      await s.ExecuteAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_id = @e", created);
    }

    _ = await s.ReceiveChildAsync(h.Child0, h.Composite, s.OriginA);
    _ = await s.ReceiveChildAsync(h.Child1, h.Composite, s.OriginA);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because("the composite was emitted after the creating event, so its children come after it, whatever their ids");
  }

  /// <summary>
  /// The one SQL order of the stored stream places the composite's children where the composite was emitted: after the
  /// creating event, before the rename the handling emitted after the composite, in their ordinal order, under either rule.
  /// </summary>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst)]
  [Arguments(StreamOrderRule.VersionFirst)]
  public async Task TheOneOrder_PlacesCompositeChildrenWhereTheCompositeWasEmitted_InTheirOrdinalOrderAsync(StreamOrderRule rule) {
    await using var s = await _scenarioAsync();
    var h = s.HandlingWhoseFirstChildSortsBelowCreation();
    // Received children first, then the rename, then the creating event: the stored order is the reverse of the origin's.
    _ = await s.ReceiveChildAsync(h.Child1, h.Composite, s.OriginA);
    _ = await s.ReceiveChildAsync(h.Child0, h.Composite, s.OriginA);
    _ = await s.ReceiveAsync(h.Renamed, s.OriginA, 13, 4L);
    _ = await s.ReceiveAsync(h.Created, s.OriginA, 10, 1L);

    await Assert.That(await s.TheOneOrderAsync(rule)).IsEquivalentTo([h.Created, h.Child0, h.Child1, h.Renamed],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each child takes its composite's place, after the creating event and before the rename, by its ordinal");
  }

  /// <summary>
  /// The creating event and the composite's children arrive in one pass, children first. The pass stores them in the
  /// order a replay folds them: the creating event first, then the children in their ordinal order.
  /// </summary>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst)]
  [Arguments(StreamOrderRule.VersionFirst)]
  public async Task CompositeChildrenReceivedTogetherWithTheCreatingEvent_AreStoredAfterIt_WhateverTheirIdsAsync(StreamOrderRule rule) {
    await using var s = await _scenarioAsync();
    if (rule == StreamOrderRule.VersionFirst) {
      await s.RuleTwoAsync();
    }
    var h = s.HandlingWhoseFirstChildSortsBelowCreation();

    await s.ReceiveInOnePassAsync(
      (h.Child1, h.Composite, 0, null), (h.Child0, h.Composite, 0, null), (h.Created, null, 10, 1L));

    await Assert.That(await s.StoredOrderAsync()).IsEquivalentTo([h.Created, h.Child0, h.Child1],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the pass stores the stream in the order its replay folds it: the children where the composite was emitted");
  }

  /// <summary>
  /// The filter's other side: a composite emitted before an event of the same handling, whose child's own id sorts after
  /// that event (its ordinal is past the event's emission ordinal). The event, which carries a commit sequence and no
  /// version (an origin that sends none), is applied first; the child that arrives after it is a straggler, because the
  /// order places it by its composite, before the event. Compared by its own id the filter would not flag it.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ACompositeChildWhoseCompositeSortsBelowAnAppliedEvent_IsDeclared_ThoughItsOwnIdSortsAboveAsync(bool completeMarks) {
    await using var s = await _scenarioAsync();
    var (composite, next, child) = s.CompositeEmittedBeforeAnEventItsChildSortsAfter();
    var applied = await s.ReceiveAsync(next, s.OriginA, 20, (long?)null);
    if (completeMarks) {
      await s.CompleteAsync(last: applied, applied: [applied]);
    } else {
      await s.CursorAsync(applied);
      await s.ExecuteAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_id = @e", applied);
    }

    var late = await s.ReceiveChildAsync(child, composite, s.OriginA);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)late))
      .Because("the composite was emitted before the applied event, so its child is folded before it");
  }

  /// <summary>One handling's ids: the creating event (ordinal 0), the composite (1) and its two children, a rename (2).</summary>
  private sealed record ChildHandling(Guid Created, Guid Composite, Guid Child0, Guid Child1, Guid Renamed);

  private sealed partial class Scenario {
    /// <summary>
    /// The first cause, of the scenario's millisecond, whose handling derives a first child that sorts below its creating
    /// event: the ids are the real derivations a service gives a handling's emissions and a receiver gives a composite's
    /// children.
    /// </summary>
    public ChildHandling HandlingWhoseFirstChildSortsBelowCreation() {
      for (var i = 1; i < 10_000; i++) {
        var cause = Id(i);
        var created = EmissionIdentity.Derive(cause, "origin", "H", EVENT_TYPE, 0);
        var composite = EmissionIdentity.Derive(cause, "origin", "H", COMPOSITE_TYPE, 1);
        var renamed = EmissionIdentity.Derive(cause, "origin", "H", EVENT_TYPE, 2);
        var child0 = CompositeChildIdentity.ForChild(composite, 0, EVENT_TYPE);
        if (string.CompareOrdinal(child0.ToString("D"), created.ToString("D")) < 0) {
          return new ChildHandling(created, composite, child0, CompositeChildIdentity.ForChild(composite, 1, EVENT_TYPE), renamed);
        }
      }
      throw new InvalidOperationException("no cause derives a first child below its creating event");
    }

    /// <summary>
    /// A cause whose handling emits a composite (ordinal 1), then another event (ordinal 2); the composite's fourth child
    /// (ordinal 3) sorts after that event by its own id, while the composite sorts before it.
    /// </summary>
    public (Guid Composite, Guid Next, Guid Child) CompositeEmittedBeforeAnEventItsChildSortsAfter() {
      var cause = Id(1);
      var composite = EmissionIdentity.Derive(cause, "origin", "H", COMPOSITE_TYPE, 1);
      var next = EmissionIdentity.Derive(cause, "origin", "H", EVENT_TYPE, 2);
      var child = CompositeChildIdentity.ForChild(composite, 3, EVENT_TYPE);
      return (composite, next, child);
    }

    /// <summary>
    /// Several deliveries in one claim and one pass of the receive chain, in the order given: each a composite's child
    /// (no position, its first hop naming the composite) when a composite is given, else an event at the origin position
    /// and version given.
    /// </summary>
    public async Task ReceiveInOnePassAsync(params (Guid Id, Guid? Composite, long Position, long? Version)[] events) {
      var instance = (Guid)TrackedGuid.New();
      var rows = string.Join(",", events.Select(e => e.Composite is { } composite
        ? $$"""
          {"MessageId": "{{e.Id}}", "HandlerName": "H", "MessageType": "{{EVENT_TYPE}}", "EnvelopeType": "MessageEnvelope",
           "Envelope": {"p": {"Probe": 1}, "h": [{"ca": "{{composite}}", "ct": "OriginMarksProbeComposite"}]}, "Metadata": {},
           "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true, "Flags": {{(int)EventFlags.NoRebroadcast}},
           "SourceServiceId": "{{OriginA}}", "SourceCommitSequence": 0}
          """
        : $$"""
          {"MessageId": "{{e.Id}}", "HandlerName": "H", "MessageType": "{{EVENT_TYPE}}", "EnvelopeType": "MessageEnvelope",
           "Envelope": {"p": {"Probe": 1}, "h": []}, "Metadata": {}, "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true,
           "Flags": 0, "SourceServiceId": "{{OriginA}}", "SourceCommitSequence": {{e.Position}}, "SourceStreamVersion": {{e.Version}}}
          """));
      await _execAsync("SELECT * FROM store_inbox_messages(@p::jsonb, @i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("p", $"[{rows}]"), ("i", instance));
      await _execAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@e)",
        ("i", instance), ("e", events.Select(e => e.Id).ToArray()));
      await _execAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
      await _execAsync("SELECT stamp_pending_commit_sequences()");
    }

    /// <summary>The stream's events in the order they are stored (by version).</summary>
    public async Task<List<Guid>> StoredOrderAsync() {
      await using var cmd = new NpgsqlCommand("SELECT event_id FROM wh_event_store WHERE stream_id = @s ORDER BY version", conn);
      cmd.Parameters.AddWithValue("s", Stream);
      var order = new List<Guid>();
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        order.Add(r.GetGuid(0));
      }
      return order;
    }

    /// <summary>
    /// A composite's child as the receiver's expansion stores it: no origin position, the fan-out flag, and its first hop
    /// (the lineage hop) naming the composite it was expanded from.
    /// </summary>
    public async Task<Guid> ReceiveChildAsync(Guid eventId, Guid composite, Guid origin) {
      var instance = (Guid)TrackedGuid.New();
      var inbox = $$"""
        [{"MessageId": "{{eventId}}", "HandlerName": "H", "MessageType": "{{EVENT_TYPE}}", "EnvelopeType": "MessageEnvelope",
          "Envelope": {"p": {"Probe": 1}, "h": [{"ca": "{{composite}}", "ct": "OriginMarksProbeComposite"}]}, "Metadata": {},
          "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true, "Flags": {{(int)EventFlags.NoRebroadcast}},
          "SourceServiceId": "{{origin}}", "SourceCommitSequence": 0}]
        """;
      await _execAsync("SELECT * FROM store_inbox_messages(@p::jsonb, @i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("p", inbox), ("i", instance));
      await _execAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @e",
        ("i", instance), ("e", eventId));
      await _execAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
      await _execAsync("SELECT stamp_pending_commit_sequences()");
      return eventId;
    }

    /// <summary>The stream's received events in the order <c>wh_received_stream_order</c> gives them under <paramref name="rule"/>.</summary>
    public async Task<List<Guid>> TheOneOrderAsync(StreamOrderRule rule) {
      await using var cmd = new NpgsqlCommand(
        "SELECT event_id FROM wh_received_stream_order(@s, @v) ORDER BY ordered_version", conn);
      cmd.Parameters.AddWithValue("s", Stream);
      cmd.Parameters.AddWithValue("v", rule == StreamOrderRule.VersionFirst);
      var order = new List<Guid>();
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        order.Add(r.GetGuid(0));
      }
      return order;
    }
  }
}
