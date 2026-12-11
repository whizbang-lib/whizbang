// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>The flags a payload in hand declares through its marker interfaces.</summary>
/// <code-under-test>src/Whizbang.Core/Messaging/EventFlagsDeriver.cs</code-under-test>
public class EventFlagsDeriverTests {
  private sealed record Plain : IEvent;
  private sealed record Collective(CollectiveScope Scope, IReadOnlyList<Guid> MatchedStreamIds) : ICollectiveEvent;
  private sealed class Composite : ICompositeEvent {
    public IEnumerable<IMessage> InnerEvents => [];
  }

  [Whizbang.Core.Attributes.TerminalEvent]
  public sealed record Closed([property: StreamId] Guid StreamId = default) : IEvent;

  [Whizbang.Core.Attributes.Superseding]
  public sealed record Replaced([property: StreamId] Guid StreamId = default) : IEvent;

  // Superseding and ephemeral, and routed stream-wide by a keyed perspective (#3013): kept whole.
  [Whizbang.Core.Attributes.Superseding]
  public sealed record RoutedStreamWide([property: StreamId] Guid StreamId = default) : IEvent;

  private sealed record EphemeralRoutedStreamWide : IEphemeralEvent;

  [Test]
  public async Task FromPayload_ATypeAKeyedPerspectiveRoutesStreamWide_IsKeptWholeAsync() {
    Whizbang.Core.Perspectives.KeyedReachCatalog.Register(
      "Tests.KeptWhole", typeof(RoutedStreamWide), Whizbang.Core.Perspectives.KeyedReach.StreamWide);
    Whizbang.Core.Perspectives.KeyedReachCatalog.Register(
      "Tests.KeptWhole", typeof(EphemeralRoutedStreamWide), Whizbang.Core.Perspectives.KeyedReach.StreamWide);

    await Assert.That(Whizbang.Core.Lifecycle.SupersedingEvents.IsSuperseding(typeof(RoutedStreamWide))).IsTrue();
    await Assert.That(EventFlagsDeriver.FromPayload(new RoutedStreamWide(), null)).IsEqualTo(EventFlags.None)
      .Because("neither reaper may delete an event a keyed perspective routes stream-wide");
    await Assert.That(EventFlagsDeriver.FromPayload(new EphemeralRoutedStreamWide(), null)).IsEqualTo(EventFlags.None);
    await Assert.That(Whizbang.Core.Lifecycle.SupersedingEvents.Types()).DoesNotContain(typeof(RoutedStreamWide))
      .Because("the superseding history walk leaves a kept type alone");
    await Assert.That(Whizbang.Core.Lifecycle.SupersedingEvents.Types()).Contains(typeof(Replaced));
  }

  [Test]
  public async Task FromPayload_Plain_NoneAsync() =>
    await Assert.That(EventFlagsDeriver.FromPayload(new Plain(), null)).IsEqualTo(EventFlags.None);

  [Test]
  public async Task FromPayload_Composite_CompositeAsync() =>
    await Assert.That(EventFlagsDeriver.FromPayload(new Composite(), null)).IsEqualTo(EventFlags.Composite);

  [Test]
  public async Task FromPayload_Collective_CollectiveAsync() =>
    await Assert.That(EventFlagsDeriver.FromPayload(new Collective(null!, []), null)).IsEqualTo(EventFlags.Collective);

  [Test]
  public async Task FromPayload_ATerminalEvent_CarriesTheTerminalBitAsync() =>
    await Assert.That(EventFlagsDeriver.FromPayload(new Closed(), null)).IsEqualTo(EventFlags.Terminal)
      .Because("the generated catalog registers [TerminalEvent] types, and the dispatch path stamps the bit from that registration");

  [Test]
  public async Task FromPayload_ASupersedingEvent_CarriesTheSupersedingBitAsync() =>
    await Assert.That(EventFlagsDeriver.FromPayload(new Replaced(), null)).IsEqualTo(EventFlags.Superseding)
      .Because("the generated catalog registers [Superseding] types, and the dispatch path stamps the bit from that registration");

  [Test]
  public async Task FromPayload_NoPayload_NoneAsync() =>
    await Assert.That(EventFlagsDeriver.FromPayload(null, null)).IsEqualTo(EventFlags.None)
      .Because("a received message whose type the catalog does not know reaches the typed fallback with no payload in hand");

  [Test]
  public async Task Derive_ByWireName_ATerminalTypeTheCatalogKnows_CarriesTheTerminalBitAsync() {
    var resolver = new EventMarkerResolver(new TerminalCatalog());

    var flags = EventFlagsDeriver.Derive(payload: null, "Probe.Contracts.AccountClosed, Probe.Contracts", resolver, null);

    await Assert.That(flags).IsEqualTo(EventFlags.Terminal)
      .Because("a received payload is a JsonElement, so the receive path reads the terminal stamp from the catalog by name");
  }

  [Test]
  public async Task Derive_ByWireName_ATypeAKeyedPerspectiveRoutesStreamWide_IsKeptWholeAsync() {
    var name = TypeNameFormatter.FormatClrTypeName(typeof(RoutedStreamWide));
    Whizbang.Core.Perspectives.KeyedReachCatalog.Register(
      "Tests.KeptWholeByName", typeof(RoutedStreamWide), Whizbang.Core.Perspectives.KeyedReach.StreamWide);
    var resolver = new EventMarkerResolver(new StampedCatalog(name));

    var kept = EventFlagsDeriver.Derive(payload: null, name + ", Probe.Contracts", resolver, null);
    var other = EventFlagsDeriver.Derive(payload: null, "Probe.Contracts.AccountClosed, Probe.Contracts", resolver, null);

    await Assert.That(kept).IsEqualTo(EventFlags.Terminal)
      .Because("the superseding stamp is dropped for a type kept whole, and every other bit stays");
    await Assert.That(other).IsEqualTo(EventFlags.Superseding | EventFlags.Terminal);
    await Assert.That(Whizbang.Core.Perspectives.KeyedReachCatalog.KeepsEveryEventNamed(name)).IsTrue();
    await Assert.That(() => Whizbang.Core.Perspectives.KeyedReachCatalog.KeepsEveryEventNamed(null!)).Throws<ArgumentNullException>();
  }

  private sealed class StampedCatalog(string keptName) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(RoutedStreamWide), keptName, "event", null) { IsTerminal = true, IsSuperseding = true },
      new(typeof(Closed), "Probe.Contracts.AccountClosed", "event", null) { IsTerminal = true, IsSuperseding = true },
    ];
  }

  private sealed class TerminalCatalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(Closed), "Probe.Contracts.AccountClosed", "event", null) { IsTerminal = true },
    ];
  }
}
