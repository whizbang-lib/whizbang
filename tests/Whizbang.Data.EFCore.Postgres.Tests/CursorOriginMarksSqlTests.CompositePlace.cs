// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3216, the place a composite's child takes when it arrives without a position (from an older producer, or stored before
/// this release): its composite's place at the top of the composite's ordinal, so after every event that shares the
/// composite's prefix and ordinal and before the next ordinal, its own id breaking the tie among its siblings. The receive
/// chain's straggler test and the one SQL order agree on it: a nested composite (emitted by a receptor of the creating event,
/// so ordinal 0 under the same prefix as the creating event) places its children after creation whatever the hashes say;
/// a child past ordinal 4095 takes the same place as its siblings; and an applied child whose own id sorts below a
/// newcomer while its place sorts above declares the newcomer late.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
public partial class CursorOriginMarksSqlTests {
  /// <summary>The creating event received and applied; the nested composite's two children arrive after it, unpositioned.</summary>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst, true)]
  [Arguments(StreamOrderRule.SequenceFirst, false)]
  [Arguments(StreamOrderRule.VersionFirst, true)]
  [Arguments(StreamOrderRule.VersionFirst, false)]
  public async Task ANestedCompositesChildrenReceivedAfterTheAppliedCreatingEvent_AreNoStragglers_WhateverTheCompositesIdAsync(
      StreamOrderRule rule, bool completeMarks) {
    await using var s = await _scenarioAsync();
    if (rule == StreamOrderRule.VersionFirst) {
      await s.RuleTwoAsync();
    }
    var h = s.NestedCompositeBelowCreation();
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
      .Because("the composite came out of the creating event's own handling, so its children come after it");
  }

  /// <summary>The one SQL order places a nested composite's children after the creating event, in their ordinal order.</summary>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst)]
  [Arguments(StreamOrderRule.VersionFirst)]
  public async Task TheOneOrder_PlacesANestedCompositesChildrenAfterTheCreatingEventAsync(StreamOrderRule rule) {
    await using var s = await _scenarioAsync();
    var h = s.NestedCompositeBelowCreation();
    _ = await s.ReceiveChildAsync(h.Child1, h.Composite, s.OriginA);
    _ = await s.ReceiveChildAsync(h.Child0, h.Composite, s.OriginA);
    _ = await s.ReceiveAsync(h.Created, s.OriginA, 10, 1L);

    await Assert.That(await s.TheOneOrderAsync(rule)).IsEquivalentTo([h.Created, h.Child0, h.Child1],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  /// <summary>
  /// A child past ordinal 4095 takes its composite's place with its siblings, before the event the handling emitted after
  /// the composite, never at the end of the prefix by its own id.
  /// </summary>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst)]
  [Arguments(StreamOrderRule.VersionFirst)]
  public async Task TheOneOrder_PlacesAChildPastOrdinal4095_WithItsSiblings_BeforeTheNextEmissionAsync(StreamOrderRule rule) {
    await using var s = await _scenarioAsync();
    var h = s.HandlingWhoseFirstChildSortsBelowCreation();
    var low = CompositeChildIdentity.ForChild(h.Composite, 4094, EVENT_TYPE);
    var saturated = CompositeChildIdentity.ForChild(h.Composite, 5000, EVENT_TYPE);
    _ = await s.ReceiveChildAsync(saturated, h.Composite, s.OriginA);
    _ = await s.ReceiveAsync(h.Renamed, s.OriginA, 13, 4L);
    _ = await s.ReceiveChildAsync(low, h.Composite, s.OriginA);
    _ = await s.ReceiveAsync(h.Created, s.OriginA, 10, 1L);

    await Assert.That(await s.TheOneOrderAsync(rule)).IsEquivalentTo([h.Created, low, saturated, h.Renamed],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  /// <summary>
  /// The straggler filter's reverse edge: a handling emits an event (ordinal 1), then a composite (ordinal 2). The
  /// composite's first child (ordinal 0) sorts below the event by its own id, while its place (the composite's ordinal)
  /// sorts above it. The child is applied first; the event, arriving later with a position, is folded before the child, so
  /// it is late, though no applied id compared on its own sorts above it.
  /// </summary>
  [Test]
  [Arguments(true, null)]
  [Arguments(false, null)]
  [Arguments(true, 5L)]
  [Arguments(false, 5L)]
  public async Task APositionedNewcomer_BelowAnAppliedChildsPlace_IsDeclared_ThoughTheChildsOwnIdSortsBelowItAsync(
      bool completeMarks, long? newcomerVersion) {
    await using var s = await _scenarioAsync();
    var (child, composite, newcomer) = s.ChildWhosePlaceSortsAboveAnEventItsIdSortsBelow();
    var applied = await s.ReceiveChildAsync(child, composite, s.OriginA);
    if (completeMarks) {
      await s.CompleteAsync(last: applied, applied: [applied]);
    } else {
      await s.CursorAsync(applied);
      await s.ExecuteAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_id = @e", applied);
    }

    var late = await s.ReceiveAsync(newcomer, s.OriginA, 20, newcomerVersion);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)late))
      .Because("the order places the applied child at its composite, after the newcomer, so the newcomer is late");
  }

  /// <summary>One nested handling's ids: the creating event, the composite its receptor emits, the composite's children.</summary>
  private sealed record NestedHandling(Guid Created, Guid Composite, Guid Child0, Guid Child1);

  private sealed partial class Scenario {
    /// <summary>
    /// The first cause, of the scenario's millisecond, whose creating event's receptor derives a composite and a first child
    /// that both sort below the creating event.
    /// </summary>
    public NestedHandling NestedCompositeBelowCreation() {
      for (var i = 1; i < 100_000; i++) {
        var cause = Id(i);
        var created = EmissionIdentity.Derive(cause, "origin", "H", EVENT_TYPE, 0);
        var composite = EmissionIdentity.Derive(created, "origin", "CreatedHandler", COMPOSITE_TYPE, 0);
        var child0 = CompositeChildIdentity.ForChild(composite, 0, EVENT_TYPE);
        if (string.CompareOrdinal(composite.ToString("D"), created.ToString("D")) < 0
            && string.CompareOrdinal(child0.ToString("D"), created.ToString("D")) < 0) {
          return new NestedHandling(created, composite, child0, CompositeChildIdentity.ForChild(composite, 1, EVENT_TYPE));
        }
      }
      throw new InvalidOperationException("no cause derives a nested composite and first child below its creating event");
    }

    /// <summary>
    /// A handling that emits an event (ordinal 1), then a composite (ordinal 2): the composite's first child sorts below
    /// the event by its own id (ordinal 0), and its place (ordinal 2) sorts above it.
    /// </summary>
    public (Guid Child, Guid Composite, Guid Newcomer) ChildWhosePlaceSortsAboveAnEventItsIdSortsBelow() {
      var cause = Id(1);
      var newcomer = EmissionIdentity.Derive(cause, "origin", "H", EVENT_TYPE, 1);
      var composite = EmissionIdentity.Derive(cause, "origin", "H", COMPOSITE_TYPE, 2);
      return (CompositeChildIdentity.ForChild(composite, 0, EVENT_TYPE), composite, newcomer);
    }
  }
}
