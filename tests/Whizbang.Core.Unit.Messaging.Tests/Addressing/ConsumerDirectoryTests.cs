// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Offloads;
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: the publisher's in-memory view of who consumes what. It stamps recipients only when it is settled, and
/// broadcasts otherwise (C3): cold until loaded, warming up until every entry held at start has been heard since, or the
/// handshake timeout; silence never shrinks an entry (C4).
/// </summary>
public class ConsumerDirectoryTests {
  private static readonly AddressedDeliveryOptions _options = new();

  private static IReadOnlyDictionary<string, JsonElement> _props(AddressedStamp stamp) => stamp.Properties!;

  private static bool _flag(AddressedStamp stamp, string name) =>
    _props(stamp).TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

  /// <summary>Stores a peer's set as the handshake would, and reloads the directory from the store.</summary>
  private static async Task _hearAsync(ConsumerDirectory directory, InMemoryConsumerDirectoryStore store, string service, long generation,
      params string[] types) {
    _ = await store.RecordEntryAsync(Entry(service, "h" + generation, types) with { Generation = generation }, CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);
  }

  private static ConsumerDirectory _restarted(InMemoryConsumerDirectoryStore store, Microsoft.Extensions.Time.Testing.FakeTimeProvider time) =>
    new(store, Microsoft.Extensions.Options.Options.Create(_options), time, NullMessageTypeCatalog.Instance,
      new AddressedDeliveryMetrics(new TestMeterFactory()), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsumerDirectory>.Instance);

  [Test]
  public async Task Stamping_ColdDirectory_BroadcastsAsync() {
    var (directory, _, _) = Directory();

    var stamp = directory.Stamp(Envelope<AddressedOrderPlaced>(), null);

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Cold);
    await Assert.That(stamp.Reason).IsEqualTo(AddressedStampReason.Cold);
    await Assert.That(_flag(stamp, AddressedDeliveryHeaders.MARKER)).IsTrue();
    await Assert.That(_flag(stamp, AddressedDeliveryHeaders.BROADCAST)).IsTrue();
  }

  [Test]
  public async Task Stamping_LoadedOverAnEmptyDirectory_IsSettledAtOnceAsync() {
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Settled).Because("nothing was held at start, so nothing is awaited");
  }

  [Test]
  public async Task Stamping_SettledDirectory_StampsEachRecipient_AndTheMarkerAsync() {
    var (directory, store, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await _hearAsync(directory, store, "Billing Service", 1, Wire<AddressedOrderPlaced>());
    await _hearAsync(directory, store, "shipping", 3, Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>());

    var stamp = directory.Stamp(Envelope<AddressedOrderPlaced>(), null);

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Settled);
    await Assert.That(stamp.Reason).IsEqualTo(AddressedStampReason.Addressed);
    await Assert.That(_props(stamp).Keys).IsEquivalentTo([
      AddressedDeliveryHeaders.MARKER, "whizbang.to.billing-service", "whizbang.to.shipping"]);
    await Assert.That(_props(stamp).Values.All(v => v.ValueKind == JsonValueKind.True)).IsTrue();
    // The same type asks the cache, not the maps, on the next publish.
    await Assert.That(directory.Stamp(Envelope<AddressedOrderPlaced>(), null).Properties).IsSameReferenceAs(stamp.Properties);
    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderShipped>())).IsEquivalentTo(["shipping"]);
  }

  [Test]
  public async Task Directory_WarmsUp_UntilEveryEntryHeldAtStartIsHeard_OrTheTimeoutAsync() {
    // A process that starts over a directory with two entries stays on broadcast until it has heard both since it
    // started (the replies to its hello), or until the handshake timeout has passed (C3, F18).
    var (_, store, time) = Directory();
    _ = await store.RecordEntryAsync(Entry("billing", "hb", Wire<AddressedOrderPlaced>()), CancellationToken.None);
    _ = await store.RecordEntryAsync(Entry("shipping", "hs", Wire<AddressedOrderPlaced>()), CancellationToken.None);
    time.Advance(TimeSpan.FromSeconds(10));
    var restarted = _restarted(store, time);

    await restarted.ReloadAsync(CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.WarmingUp);
    await Assert.That(restarted.Stamp(Envelope<AddressedOrderPlaced>(), null).Reason).IsEqualTo(AddressedStampReason.WarmingUp);

    // billing answered (another instance may have taken the reply: the reload shows it heard after this process started).
    time.Advance(TimeSpan.FromSeconds(1));
    _ = await store.NoteHeardAsync("billing", ConsumerDirectoryKinds.CONSUMED, "hb", 1, CancellationToken.None);
    await restarted.ReloadAsync(CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.WarmingUp);

    _ = await store.NoteHeardAsync("shipping", ConsumerDirectoryKinds.CONSUMED, "hs", 1, CancellationToken.None);
    await restarted.ReloadAsync(CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.Settled);
  }

  [Test]
  public async Task Directory_APeerThatNeverAnswers_HoldsTheWarmUpOnlyUntilTheTimeout_AndKeepsItsRecipientsAsync() {
    var (_, store, time) = Directory();
    _ = await store.RecordEntryAsync(Entry("billing", "hb", Wire<AddressedOrderPlaced>()), CancellationToken.None);
    time.Advance(TimeSpan.FromSeconds(10));
    var restarted = _restarted(store, time);
    await restarted.ReloadAsync(CancellationToken.None);

    time.Advance(_options.HandshakeTimeout - TimeSpan.FromSeconds(1));
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.WarmingUp);
    time.Advance(TimeSpan.FromSeconds(1));

    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.Settled);
    // Silence never shrinks: billing, never heard, is still a recipient (C4, F4).
    await Assert.That(restarted.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEquivalentTo(["billing"]);
  }

  [Test]
  public async Task Directory_AnEntryHeldAtStartThenRetired_NoLongerHoldsTheWarmUpAsync() {
    var (_, store, time) = Directory();
    _ = await store.RecordEntryAsync(Entry("billing", "hb", Wire<AddressedOrderPlaced>()), CancellationToken.None);
    time.Advance(TimeSpan.FromSeconds(10));
    var restarted = _restarted(store, time);
    await restarted.ReloadAsync(CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.WarmingUp);

    _ = await store.RetireAsync("billing", CancellationToken.None);
    await restarted.ReloadAsync(CancellationToken.None);

    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.Settled);
  }

  [Test]
  public async Task Directory_SilentEntry_KeepsItsRecipientsAsync() {
    var (directory, store, time) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await _hearAsync(directory, store, "billing", 1, Wire<AddressedOrderPlaced>());

    time.Advance(TimeSpan.FromDays(30));
    await _hearAsync(directory, store, "shipping", 1, Wire<AddressedOrderShipped>());

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Settled);
    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEquivalentTo(["billing"]);
  }

  [Test]
  public async Task Directory_OlderGenerationWithNewerTimestamp_IsIgnoredAsync() {
    // C11: the generation orders a service's sets; a later arrival of an older generation never replaces a newer one.
    var (directory, store, time) = Directory();
    await _hearAsync(directory, store, "billing", 5, Wire<AddressedOrderPlaced>());
    time.Advance(TimeSpan.FromMinutes(1));

    await _hearAsync(directory, store, "billing", 4, Wire<AddressedOrderShipped>());

    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEquivalentTo(["billing"]);
    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderShipped>())).IsEmpty();
    await Assert.That((await store.LoadAsync(CancellationToken.None)).Single().Generation).IsEqualTo(5);
  }

  [Test]
  public async Task Directory_AnAuthoredEntry_AddressesNothingAsync() {
    // #2059 fills the authored kind; until then, what a service authors never makes it a recipient.
    var (directory, store, _) = Directory();
    _ = await store.RecordEntryAsync(Entry("billing", "ha", Wire<AddressedOrderPlaced>()) with { Kind = ConsumerDirectoryKinds.AUTHORED },
      CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEmpty();
    await Assert.That(directory.HashOf("billing")).IsNull();
  }

  [Test]
  public async Task Stamping_NamespaceConsumer_IsARecipientOfEveryTypeInItsNamespaceAsync() {
    var (directory, store, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    _ = await store.RecordEntryAsync(Entry("archive", "ha") with { Namespaces = ["whizbang.core.tests.addressing"] }, CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderAudited>())).IsEquivalentTo(["archive"]);
    await Assert.That(_props(directory.Stamp(Envelope<AddressedOrderAudited>(), null)).Keys)
      .IsEquivalentTo([AddressedDeliveryHeaders.MARKER, "whizbang.to.archive"]);
  }

  /// <summary>
  /// #3375: a service not deployed since a message was renamed lists the name it had. It is sent the message, which it
  /// recognizes by its key, and counts as one that may not know a later version of it.
  /// </summary>
  [Test]
  public async Task AServiceThatListsAFormerName_IsARecipientOfTheRenamedMessage_AndMayBeBehindAsync() {
    const string former = "Whizbang.Core.Tests.Messaging.BuyerNamed, Whizbang.Core.Unit.Messaging.Tests";
    var (directory, store, _) = Directory(catalog: new RenamedCatalog(typeof(Whizbang.Core.Tests.Messaging.BuyerRenamed), former));
    await directory.ReloadAsync(CancellationToken.None);
    await _hearAsync(directory, store, "shipping", 1, Wire<AddressedOrderShipped>());
    await Assert.That(directory.MayAReaderBeBehind).IsFalse();

    await _hearAsync(directory, store, "billing", 2, former);
    _ = await store.RecordEntryAsync(Entry("audit", "h3") with { Generation = 3, Namespaces = ["whizbang.core.tests.messaging"] }, CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(directory.RecipientsOf(Wire<Whizbang.Core.Tests.Messaging.BuyerRenamed>())).IsEquivalentTo(["audit", "billing"]);
    await Assert.That(directory.RecipientsOf(former)).IsEquivalentTo(["audit", "billing"]);
    await Assert.That(directory.MayAReaderBeBehind).IsTrue();
  }

  private sealed class RenamedCatalog(Type type, string former) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [new(type, TypeNameFormatter.Format(type), "event", null) { FormerNames = [former] }];
  }

  [Test]
  public async Task Stamping_NoAddressedConsumers_StillStampsAsync() {
    // C16 and F16: a settled publisher stamps the marker on a type no one advertises; no subscription in Addressed mode
    // receives it, and every other mode ignores the stamp.
    var (directory, store, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await _hearAsync(directory, store, "billing", 1, Wire<AddressedOrderPlaced>());

    var stamp = directory.Stamp(Envelope<AddressedOrderAudited>(), null);

    await Assert.That(stamp.Reason).IsEqualTo(AddressedStampReason.Addressed);
    await Assert.That(_props(stamp).Keys).IsEquivalentTo([AddressedDeliveryHeaders.MARKER]);
  }

  [Test]
  public async Task Stamping_BodyClaimEnvelope_BroadcastsAsync() {
    // C7, F8: the real type of a body-offload claim is unknown to the publisher, so it is broadcast.
    var (directory, store, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await _hearAsync(directory, store, "billing", 1, Wire<AddressedOrderPlaced>());

    var claim = directory.Stamp(EnvelopeTypeNameHelper.Format(TypeNameFormatter.Format(typeof(BodyClaimEnvelopePayload))), null);
    var nothing = directory.Stamp(null, null);
    var unwrapped = directory.Stamp(null, new Whizbang.Core.Observability.MessageEnvelope<AddressedOrderPlaced> {
      MessageId = Whizbang.Core.ValueObjects.MessageId.From((Guid)Whizbang.Core.ValueObjects.TrackedGuid.New()),
      Payload = new AddressedOrderPlaced(Guid.Empty),
      Hops = [],
      DispatchContext = new Whizbang.Core.Observability.MessageDispatchContext {
        Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox,
        Source = Whizbang.Core.Messaging.MessageSource.Outbox
      },
    });

    await Assert.That(claim.Reason).IsEqualTo(AddressedStampReason.UnknownType);
    await Assert.That(_flag(claim, AddressedDeliveryHeaders.BROADCAST)).IsTrue();
    await Assert.That(nothing.Reason).IsEqualTo(AddressedStampReason.UnknownType);
    // With no envelope type, the payload's own type names it.
    await Assert.That(unwrapped.Reason).IsEqualTo(AddressedStampReason.Addressed);
    await Assert.That(_props(unwrapped).Keys).Contains("whizbang.to.billing");
  }

  [Test]
  public async Task Stamping_FrameworkTraffic_IsAlwaysBroadcastAsync() {
    // Framework control traffic (an integrity checkpoint rides domain event topics) must reach every service whatever
    // the directory says, so it is broadcast.
    var (directory, store, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await _hearAsync(directory, store, "billing", 1, Wire<AddressedOrderPlaced>());

    var stamp = directory.Stamp(EnvelopeTypeNameHelper.Format(TypeNameFormatter.Format(typeof(AddressedDeliveryHello))), null);

    await Assert.That(stamp.Reason).IsEqualTo(AddressedStampReason.Framework);
    await Assert.That(_flag(stamp, AddressedDeliveryHeaders.BROADCAST)).IsTrue();
  }

  [Test]
  public async Task Stamping_Disabled_StampsNothingAsync() {
    var (directory, _, _) = Directory(new AddressedDeliveryOptions { Enabled = false });
    await directory.ReloadAsync(CancellationToken.None);

    var stamp = directory.Stamp(Envelope<AddressedOrderPlaced>(), null);

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Disabled);
    await Assert.That(stamp.Reason).IsEqualTo(AddressedStampReason.Disabled);
    await Assert.That(stamp.Properties).IsNull();
  }

  [Test]
  public async Task Report_PerType_NamesWhoWouldReceiveItAsync() {
    var (directory, store, _) = Directory(catalog: new Catalog(typeof(AddressedOrderPlaced), typeof(AddressedOrderAudited)));
    await directory.ReloadAsync(CancellationToken.None);
    await _hearAsync(directory, store, "billing", 1, Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>());

    var report = directory.Report();

    await Assert.That(report.State).IsEqualTo(ConsumerDirectoryState.Settled);
    await Assert.That(report.Services.Single().ServiceName).IsEqualTo("billing");
    await Assert.That(report.Services.Single().TypeCount).IsEqualTo(2);
    await Assert.That(report.Services.Single().Complete).IsTrue();
    await Assert.That(report.Types.Select(t => t.TypeName)).IsEquivalentTo(
      [Wire<AddressedOrderAudited>(), Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>()],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(report.Types.Single(t => t.TypeName == Wire<AddressedOrderAudited>()).Recipients).IsEmpty();
    await Assert.That(report.Types.Single(t => t.TypeName == Wire<AddressedOrderPlaced>()).Recipients).IsEquivalentTo(["billing"]);
  }

}
