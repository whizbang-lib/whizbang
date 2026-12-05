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
/// broadcasts otherwise (C3); silence never shrinks an entry (C4); generations are counters (C11).
/// </summary>
public class ConsumerDirectoryTests {
  private static readonly AddressedDeliveryOptions _options = new();

  private static IReadOnlyDictionary<string, JsonElement> _props(AddressedStamp stamp) => stamp.Properties!;

  private static bool _flag(AddressedStamp stamp, string name) =>
    _props(stamp).TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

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
  public async Task Stamping_LoadedButNothingEverHeard_IsStalledAndBroadcastsAsync() {
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Stalled);
    await Assert.That(directory.Stamp(Envelope<AddressedOrderPlaced>(), null).Reason).IsEqualTo(AddressedStampReason.Stalled);
  }

  [Test]
  public async Task Stamping_SettledDirectory_StampsEachRecipient_AndTheMarkerAsync() {
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("Billing Service", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("shipping", 3, Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>()), CancellationToken.None);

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
  public async Task Stamping_NoAdvertisementWithinFreshness_BroadcastsAsync() {
    var (directory, _, time) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);

    time.Advance(_options.Freshness + TimeSpan.FromSeconds(1));

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Stalled);
    await Assert.That(directory.Stamp(Envelope<AddressedOrderPlaced>(), null).Reason).IsEqualTo(AddressedStampReason.Stalled);
  }

  [Test]
  public async Task Stamping_ReturnedPublisher_BroadcastsUntilHeardFromEveryLiveEntryAsync() {
    // A process that starts over a directory with two live entries stays on broadcast until it has heard both, or
    // until Freshness has passed, after which an unheard entry counts as silent (C3, F18).
    var (_, store, time) = Directory();
    _ = await store.RecordAdvertisementAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    _ = await store.RecordAdvertisementAsync(Advertisement("shipping", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    time.Advance(TimeSpan.FromSeconds(10));
    var restarted = new ConsumerDirectory(store, Microsoft.Extensions.Options.Options.Create(_options), time,
      NullMessageTypeCatalog.Instance, new AddressedDeliveryMetrics(new TestMeterFactory()),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsumerDirectory>.Instance, Whizbang.Core.Signals.NullSignalBus.Instance);

    await restarted.ReloadAsync(CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.WarmingUp);
    await Assert.That(restarted.Stamp(Envelope<AddressedOrderPlaced>(), null).Reason).IsEqualTo(AddressedStampReason.WarmingUp);

    await restarted.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.WarmingUp);

    // A peer instance stored shipping's fresh advertisement: the reload shows it heard after this process started.
    time.Advance(TimeSpan.FromSeconds(5));
    _ = await store.RecordAdvertisementAsync(Advertisement("shipping", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await restarted.ReloadAsync(CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.Settled);
  }

  [Test]
  public async Task Stamping_UnheardLiveEntry_CountsAsSilentOnceFreshnessPassedAsync() {
    var (_, store, time) = Directory();
    _ = await store.RecordAdvertisementAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    _ = await store.RecordAdvertisementAsync(Advertisement("shipping", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    var restarted = new ConsumerDirectory(store, Microsoft.Extensions.Options.Options.Create(_options), time,
      NullMessageTypeCatalog.Instance, new AddressedDeliveryMetrics(new TestMeterFactory()),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsumerDirectory>.Instance, Whizbang.Core.Signals.NullSignalBus.Instance);
    await restarted.ReloadAsync(CancellationToken.None);

    time.Advance(_options.Freshness);
    await restarted.ReceiveAsync(Advertisement("billing", 2, Wire<AddressedOrderPlaced>()), CancellationToken.None);

    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.Settled);
    // Silence never shrinks: shipping, unheard for Freshness, is still a recipient (C4, F4).
    await Assert.That(restarted.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEquivalentTo(["billing", "shipping"]);
  }

  [Test]
  public async Task Stamping_AnEntryLiveAtStartThenRetired_KeepsTheDirectoryWarmingUntilFreshnessAsync() {
    var (_, store, time) = Directory();
    _ = await store.RecordAdvertisementAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    time.Advance(TimeSpan.FromSeconds(10));
    var restarted = new ConsumerDirectory(store, Microsoft.Extensions.Options.Options.Create(_options), time,
      NullMessageTypeCatalog.Instance, new AddressedDeliveryMetrics(new TestMeterFactory()),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsumerDirectory>.Instance, Whizbang.Core.Signals.NullSignalBus.Instance);
    await restarted.ReloadAsync(CancellationToken.None);
    await restarted.ReceiveAsync(Advertisement("shipping", 1, Wire<AddressedOrderShipped>()), CancellationToken.None);

    _ = await restarted.RetireAsync("billing", CancellationToken.None);

    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.WarmingUp);
    time.Advance(_options.Freshness);
    await restarted.ReceiveAsync(Advertisement("shipping", 1, Wire<AddressedOrderShipped>()), CancellationToken.None);
    await Assert.That(restarted.State).IsEqualTo(ConsumerDirectoryState.Settled);
  }

  [Test]
  public async Task Directory_SilentEntry_KeepsItsRecipientsAsync() {
    var (directory, _, time) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);

    time.Advance(TimeSpan.FromDays(30));
    await directory.ReceiveAsync(Advertisement("shipping", 1, Wire<AddressedOrderShipped>()), CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Settled);
    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEquivalentTo(["billing"]);
  }

  [Test]
  public async Task Directory_OlderGenerationWithNewerTimestamp_IsIgnoredAsync() {
    // C11: the generation orders advertisements; a later arrival of an older generation never replaces a newer one.
    var (directory, store, time) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 5, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    time.Advance(TimeSpan.FromMinutes(1));

    var stale = await directory.ReceiveAsync(Advertisement("billing", 4, Wire<AddressedOrderShipped>()), CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(stale).IsFalse();
    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEquivalentTo(["billing"]);
    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderShipped>())).IsEmpty();
    await Assert.That((await store.LoadAsync(CancellationToken.None)).Single().Generation).IsEqualTo(5);
  }

  [Test]
  public async Task Stamping_NamespaceConsumer_IsARecipientOfEveryTypeInItsNamespaceAsync() {
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("archive", 1) with { Namespaces = ["whizbang.core.tests.addressing"] }, CancellationToken.None);

    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderAudited>())).IsEquivalentTo(["archive"]);
    await Assert.That(_props(directory.Stamp(Envelope<AddressedOrderAudited>(), null)).Keys)
      .IsEquivalentTo([AddressedDeliveryHeaders.MARKER, "whizbang.to.archive"]);
  }

  [Test]
  public async Task Stamping_NoAddressedConsumers_StillStampsAsync() {
    // C16 and F16: a settled publisher stamps the marker on a type no one advertises; no subscription in Addressed mode
    // receives it, and every other mode ignores the stamp.
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);

    var stamp = directory.Stamp(Envelope<AddressedOrderAudited>(), null);

    await Assert.That(stamp.Reason).IsEqualTo(AddressedStampReason.Addressed);
    await Assert.That(_props(stamp).Keys).IsEquivalentTo([AddressedDeliveryHeaders.MARKER]);
  }

  [Test]
  public async Task Stamping_BodyClaimEnvelope_BroadcastsAsync() {
    // C7, F8: the real type of a body-offload claim is unknown to the publisher, so it is broadcast.
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);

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
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);

    var stamp = directory.Stamp(EnvelopeTypeNameHelper.Format(TypeNameFormatter.Format(typeof(ConsumerDirectoryAdvertisement))), null);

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
  public async Task Applied_IsTheGenerationHeldForEveryEntryAsync() {
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 7, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("shipping", 2), CancellationToken.None);

    await Assert.That(directory.Applied()).IsEquivalentTo([new ConsumerDirectoryAck("billing", 7), new ConsumerDirectoryAck("shipping", 2)]);
  }

  [Test]
  public async Task Report_PerType_NamesWhoWouldReceiveItAsync() {
    var (directory, _, _) = Directory(catalog: new Catalog(typeof(AddressedOrderPlaced), typeof(AddressedOrderAudited)));
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>()), CancellationToken.None);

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

  [Test]
  public async Task Retire_RemovesTheEntry_AndItsRecipientsAsync() {
    // D3: an operator retires a service gone for good.
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    var changes = 0;
    directory.Changed += () => changes++;

    var retired = await directory.RetireAsync("billing", CancellationToken.None);
    var again = await directory.RetireAsync("billing", CancellationToken.None);

    await Assert.That(retired).IsTrue();
    await Assert.That(again).IsFalse();
    await Assert.That(directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEmpty();
    await Assert.That(changes).IsEqualTo(1);
    await Assert.That(async () => await directory.RetireAsync(" ", CancellationToken.None)).Throws<ArgumentException>();
  }

  [Test]
  public async Task Receive_RaisesChanged_OnlyForANewerGenerationAsync() {
    var (directory, _, _) = Directory();
    await directory.ReloadAsync(CancellationToken.None);
    var changes = 0;
    directory.Changed += () => changes++;

    var first = await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    var duplicate = await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);

    await Assert.That(first).IsTrue();
    await Assert.That(duplicate).IsFalse();
    await Assert.That(changes).IsEqualTo(1);
    await Assert.That(async () => await directory.ReceiveAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }
}
