// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Signals;
using Whizbang.Core.Transports;
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: one cycle of the consumer-directory worker, driven directly: it registers this instance's keep set, wins or
/// loses the service's window, advertises the entry on the control topic as control-class traffic, coarsens an
/// advertisement over the cap to namespaces (C10), and retires silent entries only when that is opted into (D3).
/// </summary>
public class ConsumerDirectoryWorkerCycleTests {
  private static readonly Guid _instanceId = Guid.Parse("0193d1c0-0000-7000-8000-0000000000aa");

  private sealed record Fixture(
    ConsumerDirectoryWorker Worker, AddressedStampingTransportTests.RecordingTransport Transport, InMemoryConsumerDirectoryStore Store,
    ConsumerDirectory Directory, FakeTimeProvider Time, Func<KeepSet> KeepSet, AddressedDeliveryMetrics Metrics);

  private static Fixture _build(AddressedDeliveryOptions? options = null, Func<KeepSet>? keepSet = null, ISignalBus? signals = null) {
    options ??= new AddressedDeliveryOptions();
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    var store = new InMemoryConsumerDirectoryStore(time);
    var metrics = new AddressedDeliveryMetrics(new TestMeterFactory());
    var directory = new ConsumerDirectory(store, Options.Create(options), time, NullMessageTypeCatalog.Instance, metrics,
      NullLogger<ConsumerDirectory>.Instance, signals ?? NullSignalBus.Instance);
    var transport = new AddressedStampingTransportTests.RecordingTransport();
    keepSet ??= () => KeepSet.Create([Wire<AddressedOrderPlaced>()], []);
    var worker = new ConsumerDirectoryWorker(directory, store, transport, new EnvelopeSerializer(),
      new ServiceInstanceProvider(_instanceId, "Orders", "host", 1), Options.Create(options), keepSet, new RuntimeRegistry(),
      signals ?? NullSignalBus.Instance, time, metrics, NullLogger<ConsumerDirectoryWorker>.Instance, new Whizbang.Core.RunControl.WhizbangRunPermit());
    return new Fixture(worker, transport, store, directory, time, keepSet, metrics);
  }

  [Test]
  public async Task Cycle_RegistersTheKeepSet_AndAdvertisesTheServicesEntryOnTheControlTopicAsync() {
    var fixture = _build();
    await fixture.Directory.ReceiveAsync(Advertisement("billing", 3, Wire<AddressedOrderShipped>()), CancellationToken.None);

    var cycle = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);

    await Assert.That(cycle.KeepSetChanged).IsTrue();
    await Assert.That(cycle.Retired).IsEmpty();
    var published = cycle.Published!;
    await Assert.That(published.ServiceName).IsEqualTo("Orders");
    await Assert.That(published.StreamId).IsEqualTo(ConsumerDirectoryAdvertisement.StreamFor("orders"));
    await Assert.That(published.Generation).IsEqualTo(1);
    await Assert.That(published.ProtocolLevel).IsEqualTo(ConsumerDirectoryAdvertisement.PROTOCOL_LEVEL);
    await Assert.That(published.Types).IsEquivalentTo([Wire<AddressedOrderPlaced>()]);
    await Assert.That(published.Complete).IsTrue();
    await Assert.That(published.Applied).IsEquivalentTo([new ConsumerDirectoryAck("billing", 3)]);
    var destination = fixture.Transport.Destinations.Single();
    await Assert.That(destination.Address).IsEqualTo(OperatingModeControlTopic.NAME);
    await Assert.That(ControlMessageTtl.FromMetadata(destination.Metadata)).IsEqualTo(new AddressedDeliveryOptions().Freshness)
      .Because("control-class traffic lives a few intervals; the next window resends the whole entry");
    await Assert.That(fixture.Metrics.StampedCount(AddressedStampReason.Addressed)).IsEqualTo(0);
  }

  [Test]
  public async Task Cycle_InsideTheWindow_AdvertisesNothing_UnlessForcedAsync() {
    var fixture = _build();
    _ = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);

    var quiet = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);
    var forced = await fixture.Worker.RunOnceAsync(force: true, CancellationToken.None);
    fixture.Time.Advance(new AddressedDeliveryOptions().AdvertiseInterval);
    var next = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);

    await Assert.That(quiet.KeepSetChanged).IsFalse();
    await Assert.That(quiet.Published).IsNull();
    await Assert.That(forced.Published).IsNotNull();
    await Assert.That(next.Published!.Generation).IsEqualTo(1);
    await Assert.That(fixture.Transport.Destinations.Count).IsEqualTo(3);
  }

  [Test]
  public async Task Cycle_AKeepSetThatChanged_IsRegisteredAgain_AndAdvertisedAtOnceAsAnewGenerationAsync() {
    var set = KeepSet.Create([Wire<AddressedOrderPlaced>()], []);
    var fixture = _build(keepSet: () => set);
    _ = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);

    set = KeepSet.Create([Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>()], []);
    var grown = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);

    await Assert.That(grown.KeepSetChanged).IsTrue();
    await Assert.That(grown.Published!.Generation).IsEqualTo(2);
    await Assert.That(grown.Published.Types).Count().IsEqualTo(2);
  }

  [Test]
  public async Task Directory_AutomaticRetirement_IsOffByDefaultAsync() {
    // D3: silence never retires an entry unless automatic retirement is opted into.
    var fixture = _build();
    _ = await fixture.Directory.ReceiveAsync(Advertisement("gone", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    fixture.Time.Advance(TimeSpan.FromDays(30));

    var cycle = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);

    await Assert.That(cycle.Retired).IsEmpty();
    await Assert.That(fixture.Directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEquivalentTo(["gone"]);
  }

  [Test]
  public async Task Directory_AutomaticRetirement_WhenOptedInto_RetiresSilentEntriesAsync() {
    var fixture = _build(new AddressedDeliveryOptions { AutomaticRetirement = true, RetireAfterDays = 7 });
    _ = await fixture.Directory.ReceiveAsync(Advertisement("gone", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    fixture.Time.Advance(TimeSpan.FromDays(8));

    var cycle = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);
    var quiet = await fixture.Worker.RunOnceAsync(force: false, CancellationToken.None);

    await Assert.That(cycle.Retired).IsEquivalentTo(["gone"]);
    await Assert.That(quiet.Retired).IsEmpty();
    await Assert.That(fixture.Directory.RecipientsOf(Wire<AddressedOrderPlaced>())).IsEmpty();
  }

  [Test]
  public async Task Advertisement_OverCap_FallsBackToNamespaces_AndMarksIncompleteAsync() {
    // C10: coarser is safe (a namespace recipient receives everything on its topic), truncated is not.
    var fixture = _build(new AddressedDeliveryOptions { MaxAdvertisementBytes = 1100 });
    var types = new[] { "Big.Ns.A, Asm", "Big.Ns.B, Asm", "Big.Ns.C, Asm", "Small.Ns.D, Asm" };
    var advertisement = Advertisement("orders", 1, types) with { Namespaces = ["absorbed.ns"] };

    var fitted = fixture.Worker.FitToCap(advertisement);

    await Assert.That(fitted.Complete).IsFalse();
    await Assert.That(fitted.Namespaces).IsEquivalentTo(["absorbed.ns", "big.ns"]);
    await Assert.That(fitted.Types).IsEquivalentTo(["Small.Ns.D, Asm"]);
  }

  [Test]
  public async Task Advertisement_UnderTheCap_OrWithNothingToCoarsen_GoesAsItIsAsync() {
    var roomy = _build();
    var tight = _build(new AddressedDeliveryOptions { MaxAdvertisementBytes = 1024 });
    var advertisement = Advertisement("orders", 1, "NoNamespace");

    await Assert.That(roomy.Worker.FitToCap(advertisement)).IsSameReferenceAs(advertisement);
    // A type with no namespace cannot be coarsened: the advertisement goes as it is, never truncated.
    var unfit = tight.Worker.FitToCap(advertisement with { Types = [new string('x', 2000)] });
    await Assert.That(unfit.Types).Count().IsEqualTo(1);
    await Assert.That(unfit.Complete).IsTrue();
  }

  [Test]
  public async Task Handler_StoresANewerGeneration_AndSignalsEveryInstanceToReloadAsync() {
    var signals = new RecordingSignalBus();
    var fixture = _build(signals: signals);
    var handler = new ConsumerDirectoryControlHandler(fixture.Directory, signals);

    await handler.HandleAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await handler.HandleAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await fixture.Directory.RetireAsync("billing", CancellationToken.None);

    await Assert.That(handler.MessageType).IsEqualTo(typeof(ConsumerDirectoryAdvertisement));
    await Assert.That(signals.Published).IsEqualTo(2).Because("one for the newer generation, none for its repeat, one for the retirement");
    await Assert.That(() => new ConsumerDirectoryControlHandler(null!, signals)).Throws<ArgumentNullException>();
    await Assert.That(() => new ConsumerDirectoryControlHandler(fixture.Directory, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Worker_RequiresEveryDependencyAsync() {
    var f = _build();
    var serializer = new EnvelopeSerializer();
    var instance = new ServiceInstanceProvider(_instanceId, "Orders", "host", 1);
    var options = Options.Create(new AddressedDeliveryOptions());
    var registry = new RuntimeRegistry();
    var logger = NullLogger<ConsumerDirectoryWorker>.Instance;
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    ConsumerDirectoryWorker make(int nulled) => new(
      nulled == 0 ? null! : f.Directory, nulled == 1 ? null! : f.Store, nulled == 2 ? null! : f.Transport,
      nulled == 3 ? null! : serializer, nulled == 4 ? null! : instance, nulled == 5 ? null! : options,
      nulled == 6 ? null! : f.KeepSet, nulled == 7 ? null! : registry, nulled == 8 ? null! : NullSignalBus.Instance,
      nulled == 9 ? null! : f.Time, nulled == 10 ? null! : f.Metrics, nulled == 11 ? null! : logger, nulled == 12 ? null! : permit);

    for (var i = 0; i < 13; i++) {
      var nulled = i;
      await Assert.That(() => make(nulled)).Throws<ArgumentNullException>();
    }
    await Assert.That(make(-1).RunPermit).IsSameReferenceAs(permit);
    await Assert.That(() => new ConsumerDirectory(f.Store, options, f.Time, NullMessageTypeCatalog.Instance, f.Metrics,
      NullLogger<ConsumerDirectory>.Instance, null!)).Throws<ArgumentNullException>();
  }

  /// <summary>A signal bus that counts what is published and hands subscribers nothing.</summary>
  internal sealed class RecordingSignalBus : ISignalBus {
    private readonly List<Func<ConsumerDirectoryChangedSignal, ValueTask>> _handlers = [];

    public int Published { get; private set; }

    public async ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
        where TSignal : ISignal {
      Published++;
      if (signal is ConsumerDirectoryChangedSignal changed) {
        foreach (var handler in _handlers.ToList()) {
          await handler(changed);
        }
      }
    }

    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal {
      var typed = (Func<ConsumerDirectoryChangedSignal, ValueTask>)(object)handler;
      _handlers.Add(typed);
      return new Subscription(() => _handlers.Remove(typed));
    }

    private sealed class Subscription(Action dispose) : ISignalSubscription {
      public void Dispose() => dispose();
    }
  }

}
