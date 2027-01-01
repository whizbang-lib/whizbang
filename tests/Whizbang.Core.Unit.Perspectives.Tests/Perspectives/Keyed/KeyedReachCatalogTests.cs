// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives.Keyed;

/// <summary>
/// The reach catalog (#3013): each keyed perspective's routes, one row or stream-wide, and which event types maintenance
/// must keep whole.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/KeyedReachCatalog.cs</code-under-test>
public class KeyedReachCatalogTests {
  private static readonly string[] _byPerspective = ["Tests.ReachA", "Tests.ReachA", "Tests.ReachB"];
  private sealed record OneRowEvent : IEvent;
  private sealed record StreamWideEvent : IEvent;
  private sealed record AllowedStreamWideEvent : IEvent;
  private sealed record Unrouted : IEvent;

  [Test]
  public async Task Register_RecordsEachRoutesReach_AndKeepsTheStreamWideTypesNoPerspectiveAllowsReapingAsync() {
    KeyedReachCatalog.Register("Tests.ReachB", typeof(StreamWideEvent), KeyedReach.StreamWide);
    KeyedReachCatalog.Register("Tests.ReachA", typeof(OneRowEvent), KeyedReach.OneRow);
    KeyedReachCatalog.Register("Tests.ReachA", typeof(AllowedStreamWideEvent), KeyedReach.StreamWide, reapingAllowed: true);

    await Assert.That(KeyedReachCatalog.ReachOf("Tests.ReachA", typeof(OneRowEvent))).IsEqualTo(KeyedReach.OneRow);
    await Assert.That(KeyedReachCatalog.ReachOf("Tests.ReachB", typeof(StreamWideEvent))).IsEqualTo(KeyedReach.StreamWide);
    await Assert.That(KeyedReachCatalog.ReachOf("Tests.ReachA", typeof(Unrouted))).IsNull();
    await Assert.That(KeyedReachCatalog.KeepsEveryEvent(typeof(StreamWideEvent))).IsTrue();
    await Assert.That(KeyedReachCatalog.KeepsEveryEvent(typeof(OneRowEvent))).IsFalse()
      .Because("a one-row event carries its row's state, which a newer one of its key replaces");
    await Assert.That(KeyedReachCatalog.KeepsEveryEvent(typeof(AllowedStreamWideEvent))).IsFalse()
      .Because("the perspective accepted that maintenance reaps it");
    var ours = KeyedReachCatalog.Routes().Where(static r => r.PerspectiveName.StartsWith("Tests.Reach", StringComparison.Ordinal)).ToList();
    await Assert.That(ours.Select(static r => r.PerspectiveName)).IsEquivalentTo(
      _byPerspective, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(ours[0].ReapingAllowed).IsTrue().Because("routes are listed by perspective, then event type name");
  }

  [Test]
  public async Task Arguments_AreCheckedAsync() {
    await Assert.That(() => KeyedReachCatalog.Register(" ", typeof(OneRowEvent), KeyedReach.OneRow)).Throws<ArgumentException>();
    await Assert.That(() => KeyedReachCatalog.Register("Tests.Reach", null!, KeyedReach.OneRow)).Throws<ArgumentNullException>();
    await Assert.That(() => KeyedReachCatalog.KeepsEveryEvent(null!)).Throws<ArgumentNullException>();
  }
}
