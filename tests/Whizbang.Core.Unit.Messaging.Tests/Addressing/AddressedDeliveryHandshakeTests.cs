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
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847, the 2026-12-06 handshake: a starting service says hello to every service; each live service answers once,
/// addressed to it alone (C19); a set travels only when the hashes differ (C17); a changed set is broadcast and each
/// service that stores it acknowledges it; a checkpoint carrying a hash this service does not hold redoes the exchange
/// (C18); retirement is a fleet notice whose call counts the confirmations (C20); a message for another service, the
/// service's own echo and a protocol range that does not overlap are ignored.
/// </summary>
public class AddressedDeliveryHandshakeTests {
  private static readonly string _placed = Wire<AddressedOrderPlaced>();
  private static readonly string _shipped = Wire<AddressedOrderShipped>();
  private static readonly string _audited = Wire<AddressedOrderAudited>();

  /// <summary>Records what a service sends, and hands it to the services wired to it (each decides whether it is for it).</summary>
  internal sealed class Wire : IAddressedDeliverySender {
    public List<IAddressedDeliveryMessage> Sent { get; } = [];
    public List<Svc> Peers { get; } = [];
    public bool Deliver { get; set; } = true;
    public Exception? Fail { get; set; }

    public async Task SendAsync(IAddressedDeliveryMessage message, CancellationToken cancellationToken) {
      if (Fail is { } fail) {
        throw fail;
      }
      Sent.Add(message);
      if (Deliver) {
        foreach (var peer in Peers.ToList()) {
          await peer.Handshake.HandleAsync(message, cancellationToken);
        }
      }
    }

    public IReadOnlyList<T> Of<T>() => [.. Sent.OfType<T>()];
  }

  internal sealed class Svc {
    public required string Name { get; init; }
    public required AddressedDeliveryHandshake Handshake { get; init; }
    public required ConsumerDirectory Directory { get; init; }
    public required InMemoryConsumerDirectoryStore Store { get; init; }
    public required Wire Wire { get; init; }
    public required RecordingSignalBus Signals { get; init; }
    public required AddressedDeliveryMetrics Metrics { get; init; }
    public required System.Runtime.CompilerServices.StrongBox<KeepSet> Box { get; init; }

    public KeepSet KeepSet {
      get => Box.Value!;
      set => Box.Value = value;
    }
  }

  private static Svc _service(
      string name, string[] types, FakeTimeProvider? time = null, AddressedDeliveryOptions? options = null,
      InMemoryConsumerDirectoryStore? store = null, RecordingSignalBus? signals = null, Guid? instanceId = null,
      int? integrityLevel = null) {
    time ??= new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    options ??= new AddressedDeliveryOptions();
    store ??= new InMemoryConsumerDirectoryStore(time);
    signals ??= new RecordingSignalBus();
    var metrics = new AddressedDeliveryMetrics(new TestMeterFactory());
    var directory = new ConsumerDirectory(store, Options.Create(options), time, NullMessageTypeCatalog.Instance, metrics,
      NullLogger<ConsumerDirectory>.Instance);
    var wire = new Wire();
    var box = new System.Runtime.CompilerServices.StrongBox<KeepSet>(KeepSet.Create(types, []));
    var handshake = new AddressedDeliveryHandshake(directory, store, wire,
      new ServiceInstanceProvider(instanceId ?? Guid.NewGuid(), name, "host", 1), () => box.Value!, signals,
      Options.Create(options), time, metrics, NullLogger<AddressedDeliveryHandshake>.Instance,
      integrityLevel is { } level ? new IntegrityCapabilityAnnouncement(level) : null);
    return new Svc {
      Name = name,
      Handshake = handshake,
      Directory = directory,
      Store = store,
      Wire = wire,
      Signals = signals,
      Metrics = metrics,
      Box = box,
    };
  }

  private static void _connect(params Svc[] services) {
    foreach (var from in services) {
      from.Wire.Peers.AddRange(services.Where(s => !ReferenceEquals(s, from)));
    }
  }

  [Test]
  public async Task Start_RecordsItsOwnSet_AndSaysHelloToEveryServiceAsync() {
    var orders = _service("Orders", [_placed]);

    var built = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    orders.Wire.Sent.Clear();
    await orders.Handshake.AnnounceAsync(to: null, CancellationToken.None);

    var hello = orders.Wire.Of<AddressedDeliveryHello>().Single();
    await Assert.That(hello.Sender).IsEqualTo("Orders");
    await Assert.That(hello.Recipient).IsNull();
    await Assert.That(hello.StreamId).IsEqualTo(AddressedDeliveryControlTopic.StreamFor("Orders"));
    await Assert.That(hello.KeepSetHash).IsEqualTo(orders.KeepSet.Fingerprint);
    await Assert.That(hello.Generation).IsEqualTo(built.Generation);
    await Assert.That(hello.ProtocolMin).IsEqualTo(AddressedDeliveryProtocol.MIN);
    await Assert.That(hello.ProtocolMax).IsEqualTo(AddressedDeliveryProtocol.MAX);
    await Assert.That(hello.Held).IsEmpty().Because("a service never lists itself among the peers it holds");
    await Assert.That(orders.Handshake.OwnKeepSetHash).IsEqualTo(orders.KeepSet.Fingerprint);
    await Assert.That(orders.Directory.RecipientsOf(_placed)).IsEquivalentTo(["Orders"])
      .Because("a service records its own set, since it may consume what it publishes");
  }

  [Test]
  public async Task Announce_BeforeAnyRefresh_RefreshesFirst_AndListsTheHashHeldForEachPeerAsync() {
    var orders = _service("orders", [_placed]);
    _ = await orders.Store.RecordEntryAsync(Entry("billing", "hb", _shipped), CancellationToken.None);
    _ = await orders.Store.RecordEntryAsync(Entry("shipping", "ha", _shipped) with { Kind = ConsumerDirectoryKinds.AUTHORED },
      CancellationToken.None);
    await orders.Directory.ReloadAsync(CancellationToken.None);
    var before = orders.Handshake.OwnKeepSetHash;

    await orders.Handshake.AnnounceAsync(to: "billing", CancellationToken.None);

    await Assert.That(before).IsNull().Because("no set is built before the first refresh");

    var hello = orders.Wire.Of<AddressedDeliveryHello>().Single();
    await Assert.That(hello.Recipient).IsEqualTo("billing");
    await Assert.That(hello.KeepSetHash).IsEqualTo(orders.KeepSet.Fingerprint);
    await Assert.That(hello.Held).IsEquivalentTo([new HeldKeepSetHash("billing", "hb")])
      .Because("only what a peer consumes is exchanged; an authored entry is not (#2059)");
  }

  [Test]
  public async Task Hello_WithTheHashThePeerHolds_IsAnsweredWithoutTheSetAsync() {
    var orders = _service("orders", [_placed]);
    var billing = _service("billing", [_shipped]);
    _ = await billing.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    _ = await billing.Store.RecordEntryAsync(Entry("orders", orders.KeepSet.Fingerprint, _placed), CancellationToken.None);
    billing.Wire.Sent.Clear();

    await billing.Handshake.HandleAsync(new AddressedDeliveryHello {
      StreamId = AddressedDeliveryControlTopic.StreamFor("orders"),
      Sender = "orders",
      ProtocolMin = 1,
      ProtocolMax = 1,
      KeepSetHash = orders.KeepSet.Fingerprint,
      Held = [new HeldKeepSetHash("billing", billing.KeepSet.Fingerprint)],
    }, CancellationToken.None);

    var here = billing.Wire.Of<AddressedDeliveryHere>().Single();
    await Assert.That(billing.Wire.Sent).Count().IsEqualTo(1);
    await Assert.That(here.Sender).IsEqualTo("billing");
    await Assert.That(here.Recipient).IsEqualTo("orders");
    await Assert.That(here.KeepSetHash).IsEqualTo(billing.KeepSet.Fingerprint);
    await Assert.That(here.KeepSet).IsNull().Because("the hello showed orders holds billing's current hash");
    await Assert.That(here.NeedsYourKeepSet).IsFalse();
    await Assert.That(here.HeldHashOfYou).IsEqualTo(orders.KeepSet.Fingerprint);
  }

  [Test]
  public async Task Hello_WithAStaleHeldHash_IsAnsweredWithTheSet_AndAnUnknownSenderIsAskedForItsAsync() {
    var billing = _service("billing", [_shipped]);

    await billing.Handshake.HandleAsync(new AddressedDeliveryHello {
      StreamId = AddressedDeliveryControlTopic.StreamFor("orders"),
      Sender = "orders",
      KeepSetHash = "orders-hash",
      Held = [new HeldKeepSetHash("BILLING", "stale")],
    }, CancellationToken.None);

    var here = billing.Wire.Of<AddressedDeliveryHere>().Single();
    await Assert.That(here.KeepSet!.Hash).IsEqualTo(billing.KeepSet.Fingerprint);
    await Assert.That(here.KeepSet.Types).IsEquivalentTo([_shipped]);
    await Assert.That(here.KeepSet.Kind).IsEqualTo(ConsumerDirectoryKinds.CONSUMED);
    await Assert.That(here.KeepSet.Complete).IsTrue();
    await Assert.That(here.NeedsYourKeepSet).IsTrue().Because("billing holds nothing for orders");
    await Assert.That(here.HeldHashOfYou).IsNull();
    await Assert.That(here.ProtocolMax).IsEqualTo(AddressedDeliveryProtocol.MAX);
  }

  [Test]
  public async Task Here_AskingForTheSet_IsAnsweredWithTheSetToTheAskerAloneAsync() {
    var orders = _service("orders", [_placed]);
    _ = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    orders.Wire.Sent.Clear();

    await orders.Handshake.HandleAsync(new AddressedDeliveryHere {
      StreamId = AddressedDeliveryControlTopic.StreamFor("billing"),
      Sender = "billing",
      Recipient = "orders",
      KeepSetHash = "hb",
      KeepSet = new AddressedKeepSet { Hash = "hb", Generation = 4, Types = [_shipped], Complete = true },
      NeedsYourKeepSet = true,
    }, CancellationToken.None);

    var sent = orders.Wire.Of<AddressedDeliveryKeepSet>().Single();
    await Assert.That(orders.Wire.Sent).Count().IsEqualTo(1);
    await Assert.That(sent.Recipient).IsEqualTo("billing");
    await Assert.That(sent.KeepSet.Hash).IsEqualTo(orders.KeepSet.Fingerprint);
    await Assert.That(sent.KeepSet.Types).IsEquivalentTo([_placed]);
    await Assert.That(orders.Directory.RecipientsOf(_shipped)).IsEquivalentTo(["billing"]).Because("the reply's set was stored");
    await Assert.That(orders.Signals.Published.OfType<ConsumerDirectoryChangedSignal>()).IsNotEmpty()
      .Because("every instance reloads what was stored");
  }

  [Test]
  public async Task TwoServices_ExchangeTheirSets_AndARestartWithAnUnchangedSetMovesOnlyHelloAndReplyAsync() {
    var orders = _service("orders", [_placed]);
    var billing = _service("billing", [_shipped]);
    _connect(orders, billing);
    _ = await billing.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    _ = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    orders.Wire.Sent.Clear();
    billing.Wire.Sent.Clear();

    await orders.Handshake.AnnounceAsync(to: null, CancellationToken.None);

    await Assert.That(orders.Directory.RecipientsOf(_shipped)).IsEquivalentTo(["billing"]);
    await Assert.That(billing.Directory.RecipientsOf(_placed)).IsEquivalentTo(["orders"]);

    // orders restarts on the same database with the same set: a new process, the same store.
    var restarted = _service("orders", [_placed], store: orders.Store);
    restarted.Wire.Peers.Add(billing);
    billing.Wire.Peers.Clear();
    billing.Wire.Peers.Add(restarted);
    billing.Wire.Sent.Clear();
    _ = await restarted.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    restarted.Wire.Sent.Clear();
    await restarted.Handshake.AnnounceAsync(to: null, CancellationToken.None);

    await Assert.That(restarted.Wire.Sent.Select(m => m.GetType().Name)).IsEquivalentTo([nameof(AddressedDeliveryHello)]);
    await Assert.That(billing.Wire.Sent.Select(m => m.GetType().Name)).IsEquivalentTo([nameof(AddressedDeliveryHere)]);
    await Assert.That(billing.Wire.Of<AddressedDeliveryHere>().Single().KeepSet).IsNull();
    await Assert.That(restarted.Directory.RecipientsOf(_shipped)).IsEquivalentTo(["billing"]);
  }

  [Test]
  public async Task TypesChanged_BroadcastsTheNewSet_AndEachStoringServiceAcknowledgesItAsync() {
    var orders = _service("orders", [_placed]);
    var billing = _service("billing", [_shipped]);
    _connect(orders, billing);
    _ = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    _ = await billing.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    await orders.Handshake.AnnounceAsync(to: null, CancellationToken.None);
    orders.Wire.Sent.Clear();
    billing.Wire.Sent.Clear();

    orders.KeepSet = KeepSet.Create([_placed, _audited], []);
    var built = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);

    var broadcast = orders.Wire.Of<AddressedDeliveryKeepSet>().Single();
    await Assert.That(built.Changed).IsTrue();
    await Assert.That(broadcast.Recipient).IsNull();
    await Assert.That(broadcast.KeepSet.Hash).IsEqualTo(orders.KeepSet.Fingerprint);
    await Assert.That(broadcast.KeepSet.Generation).IsEqualTo(built.Generation);
    await Assert.That(billing.Directory.RecipientsOf(_audited)).IsEquivalentTo(["orders"]);
    var ack = billing.Wire.Of<AddressedDeliveryHere>().Single();
    await Assert.That(ack.Recipient).IsEqualTo("orders");
    await Assert.That(ack.HeldHashOfYou).IsEqualTo(orders.KeepSet.Fingerprint).Because("the acknowledgment phase 3's bridge waits for");
    await Assert.That(ack.KeepSet).IsNull();
    await Assert.That(ack.NeedsYourKeepSet).IsFalse();

    // A refresh that moves nothing sends nothing.
    orders.Wire.Sent.Clear();
    _ = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    await Assert.That(orders.Wire.Sent).IsEmpty();
  }

  [Test]
  public async Task Here_WithAHashThatDiffersAndNoSet_RedoesTheExchange_OncePerTimeoutAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var orders = _service("orders", [_placed], time);
    _ = await orders.Store.RecordEntryAsync(Entry("billing", "old", _shipped), CancellationToken.None);
    var here = new AddressedDeliveryHere {
      StreamId = AddressedDeliveryControlTopic.StreamFor("billing"),
      Sender = "billing",
      Recipient = "orders",
      KeepSetHash = "new",
    };

    await orders.Handshake.HandleAsync(here, CancellationToken.None);
    await orders.Handshake.HandleAsync(here, CancellationToken.None);
    time.Advance(new AddressedDeliveryOptions().HandshakeTimeout);
    await orders.Handshake.HandleAsync(here, CancellationToken.None);

    await Assert.That(orders.Wire.Of<AddressedDeliveryHello>().Select(h => h.Recipient!)).IsEquivalentTo(["billing", "billing"])
      .Because("a redo is asked at most once per handshake timeout per peer");
  }

  [Test]
  public async Task Checkpoint_WithAHashThisServiceDoesNotHold_RedoesTheExchangeAsync() {
    var orders = _service("orders", [_placed]);
    _ = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    _ = await orders.Store.RecordEntryAsync(Entry("billing", "hb", _shipped), CancellationToken.None);
    await orders.Directory.ReloadAsync(CancellationToken.None);
    orders.Wire.Sent.Clear();

    await orders.Handshake.ObservePeerHashAsync("billing", "hb", CancellationToken.None);
    await orders.Handshake.ObservePeerHashAsync("billing", null, CancellationToken.None);
    await orders.Handshake.ObservePeerHashAsync("ORDERS", "anything", CancellationToken.None);
    await Assert.That(orders.Wire.Sent).IsEmpty().Because("a matching hash, no hash (an older release) and its own checkpoint need nothing");

    await orders.Handshake.ObservePeerHashAsync("billing", "hb-changed", CancellationToken.None);
    await orders.Handshake.ObservePeerHashAsync("shipping", "hs", CancellationToken.None);

    var hellos = orders.Wire.Of<AddressedDeliveryHello>();
    await Assert.That(hellos.Select(h => h.Recipient!)).IsEquivalentTo(["billing", "shipping"]);
    await Assert.That(hellos[0].Held).Contains(new HeldKeepSetHash("billing", "hb"));
    await Assert.That(orders.Metrics.DriftDetectedCount).IsEqualTo(2);
  }

  [Test]
  public async Task Checkpoint_ARedoThatCannotBeSent_IsLogged_AndTheCheckpointGoesOnAsync() {
    // The checkpoint that carried the hash must not fail because the broker refused the redo; the next one asks again.
    var orders = _service("orders", [_placed]);
    _ = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    orders.Wire.Fail = new InvalidOperationException("the broker is unreachable");

    await orders.Handshake.ObservePeerHashAsync("billing", "hb", CancellationToken.None);

    await Assert.That(orders.Wire.Sent).IsEmpty();
    await Assert.That(orders.Metrics.DriftDetectedCount).IsEqualTo(0).Because("no exchange was redone");
  }

  [Test]
  public async Task AMessageForAnotherService_ItsOwnEcho_AndANonOverlappingProtocol_AreIgnoredAsync() {
    var orders = _service("orders", [_placed]);

    await orders.Handshake.HandleAsync(new AddressedDeliveryHere {
      StreamId = AddressedDeliveryControlTopic.StreamFor("billing"),
      Sender = "billing",
      Recipient = "shipping",
      KeepSetHash = "h",
      NeedsYourKeepSet = true,
    }, CancellationToken.None);
    await orders.Handshake.HandleAsync(new AddressedDeliveryHello {
      StreamId = AddressedDeliveryControlTopic.StreamFor("orders"),
      Sender = "Orders",
      KeepSetHash = "h",
    }, CancellationToken.None);
    await orders.Handshake.HandleAsync(new AddressedDeliveryHello {
      StreamId = AddressedDeliveryControlTopic.StreamFor("billing"),
      Sender = "billing",
      KeepSetHash = "h",
      ProtocolMin = 7,
      ProtocolMax = 9,
    }, CancellationToken.None);

    await Assert.That(orders.Wire.Sent).IsEmpty();
    await Assert.That(orders.Metrics.ReceivedCount("not_addressed")).IsEqualTo(1);
    await Assert.That(orders.Metrics.ReceivedCount("own")).IsEqualTo(1);
    await Assert.That(orders.Metrics.ReceivedCount("incompatible")).IsEqualTo(1);
  }

  [Test]
  public async Task Protocol_NegotiatesTheHighestCommonVersion_AndAMissingRangeReadsAsOneAsync() {
    await Assert.That(AddressedDeliveryProtocol.Negotiate(0, 0)).IsEqualTo(1);
    await Assert.That(AddressedDeliveryProtocol.Negotiate(1, 5)).IsEqualTo(AddressedDeliveryProtocol.MAX);
    await Assert.That(AddressedDeliveryProtocol.Negotiate(1, 1)).IsEqualTo(1).Because("a service on an earlier release is still understood");
    await Assert.That(AddressedDeliveryProtocol.Negotiate(AddressedDeliveryProtocol.MAX + 1, AddressedDeliveryProtocol.MAX + 4)).IsEqualTo(0);
    await Assert.That(AddressedDeliveryProtocol.Negotiate(3, 1)).IsEqualTo(0).Because("a reversed range is malformed");
  }

  [Test]
  public async Task Retire_BroadcastsANotice_AndCountsEachServicesConfirmationAsync() {
    var orders = _service("orders", [_placed]);
    var billing = _service("billing", [_shipped]);
    var shipping = _service("shipping", [_audited]);
    _connect(orders, billing, shipping);
    foreach (var svc in new[] { orders, billing, shipping }) {
      _ = await svc.Handshake.RefreshOwnSetAsync(CancellationToken.None);
      _ = await svc.Store.RecordEntryAsync(Entry("gone", "hg", _audited), CancellationToken.None);
    }
    await orders.Handshake.AnnounceAsync(to: null, CancellationToken.None);

    var result = await orders.Handshake.RetireAsync("gone", CancellationToken.None);

    await Assert.That(result.ServiceName).IsEqualTo("gone");
    await Assert.That(result.RetiredHere).IsTrue();
    await Assert.That(result.Notified).IsEqualTo(2).Because("every other service in this service's directory");
    await Assert.That(result.Confirmed).IsEquivalentTo(["billing", "shipping"]);
    foreach (var svc in new[] { orders, billing, shipping }) {
      await Assert.That(svc.Directory.RecipientsOf(_audited)).DoesNotContain("gone");
    }
    await Assert.That(orders.Wire.Of<AddressedDeliveryRetired>().Single().Recipient).IsNull();
    await Assert.That(billing.Wire.Of<AddressedDeliveryRetirementApplied>().Single().Removed).IsTrue();
  }

  [Test]
  public async Task Retired_NamingThisService_IsConfirmed_WithoutRemovingItsOwnEntryAsync() {
    var orders = _service("orders", [_placed]);
    _ = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);
    orders.Wire.Sent.Clear();

    await orders.Handshake.HandleAsync(new AddressedDeliveryRetired {
      StreamId = AddressedDeliveryControlTopic.StreamFor("ops"),
      Sender = "ops",
      RetirementId = Guid.NewGuid(),
      ServiceName = "ORDERS",
    }, CancellationToken.None);

    var applied = orders.Wire.Of<AddressedDeliveryRetirementApplied>().Single();
    await Assert.That(applied.Recipient).IsEqualTo("ops");
    await Assert.That(applied.Removed).IsFalse();
    await Assert.That(orders.Directory.RecipientsOf(_placed)).IsEquivalentTo(["orders"]);
  }

  [Test]
  public async Task KeepSet_OverCap_FallsBackToNamespaces_AndMarksIncompleteAsync() {
    var types = Enumerable.Range(0, 400).Select(i => $"Big.Namespace.Type{i:D4}, Big.Assembly").Append("Small.Ns.One, Small")
      .Append("Plain, Plain").ToArray();
    var orders = _service("orders", types, options: new AddressedDeliveryOptions { MaxKeepSetBytes = 2048 });
    var built = await orders.Handshake.RefreshOwnSetAsync(CancellationToken.None);

    var fitted = orders.Handshake.FitToCap(built);
    var small = orders.Handshake.FitToCap(built with { KeepSet = KeepSet.Create(["Small.Ns.One, Small"], []) });
    var nothingToCoarsen = orders.Handshake.FitToCap(built with { KeepSet = KeepSet.Create([], [.. Enumerable.Range(0, 400).Select(i => $"ns{i:D4}.long.namespace.name")]) });

    await Assert.That(fitted.Complete).IsFalse();
    await Assert.That(fitted.Namespaces).Contains("big.namespace");
    await Assert.That(fitted.Types).IsEquivalentTo(["Plain, Plain", "Small.Ns.One, Small"])
      .Because("a type with no namespace has nothing to coarsen to and goes as it is");
    await Assert.That(fitted.Hash).IsEqualTo(built.KeepSet.Fingerprint).Because("the hash names the set, whatever form it travels in");
    await Assert.That(small.Complete).IsTrue();
    await Assert.That(nothingToCoarsen.Complete).IsTrue().Because("with no type left to coarsen the set goes as it is");
  }

  [Test]
  public async Task Retire_WithNoOtherServiceInTheDirectory_ReturnsAtOnceAsync() {
    var orders = _service("orders", [_placed]);
    _ = await orders.Store.RecordEntryAsync(Entry("gone", "hg", _shipped), CancellationToken.None);
    await orders.Directory.ReloadAsync(CancellationToken.None);

    var result = await orders.Handshake.RetireAsync("Gone", CancellationToken.None);

    await Assert.That(result.Notified).IsEqualTo(0).Because("the retired service itself is not asked to confirm");
    await Assert.That(result.Confirmed).IsEmpty();
    await Assert.That(orders.Wire.Of<AddressedDeliveryRetired>().Single().ServiceName).IsEqualTo("Gone");
  }

  [Test]
  public async Task RetirementConfirmed_CrossesTheSignalBusAsItsPayloadAsync() {
    var signal = new AddressedRetirementConfirmedSignal(Guid.Parse("0193d1c0-0000-7000-8000-0000000000ff"), "billing service");

    var read = AddressedRetirementConfirmedSignal.FromPayload(signal.Payload);

    await Assert.That(read).IsEqualTo(signal);
    await Assert.That(() => AddressedRetirementConfirmedSignal.FromPayload(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task APeerInstancesSignal_WhoseReloadFails_IsLogged_AndDoesNotThrowAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var store = new FailingLoadStore(new InMemoryConsumerDirectoryStore(time));
    var signals = new RecordingSignalBus();
    var logger = new CapturingLogger();
    var options = Options.Create(new AddressedDeliveryOptions());
    var metrics = new AddressedDeliveryMetrics(new TestMeterFactory());
    var directory = new ConsumerDirectory(store, options, time, NullMessageTypeCatalog.Instance, metrics, NullLogger<ConsumerDirectory>.Instance);
    using var handshake = new AddressedDeliveryHandshake(directory, store, new Wire(), new ServiceInstanceProvider(Guid.NewGuid(), "orders", "host", 1),
      () => KeepSet.Create([_placed], []), signals, options, time, metrics, logger);
    store.FailLoads = true;

    await signals.PublishAsync(new ConsumerDirectoryChangedSignal());

    await Assert.That(logger.Warnings).IsEqualTo(1);
  }

  /// <summary>A store whose loads fail once the test says so.</summary>
  private sealed class FailingLoadStore(IConsumerDirectoryStore inner) : IConsumerDirectoryStore {
    public bool FailLoads { get; set; }

    public Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) =>
      inner.RegisterInstanceKeepSetAsync(keepSet, cancellationToken);

    public Task<ServiceKeepSet> BuildServiceKeepSetAsync(string serviceName, TimeSpan shrinkDwell, CancellationToken cancellationToken) =>
      inner.BuildServiceKeepSetAsync(serviceName, shrinkDwell, cancellationToken);

    public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) =>
      inner.ReadKeepSetMembersAsync(serviceName, cancellationToken);

    public Task<bool> RecordEntryAsync(ConsumerDirectoryEntry entry, CancellationToken cancellationToken) => inner.RecordEntryAsync(entry, cancellationToken);

    public Task<HeldHashComparison> NoteHeardAsync(string serviceName, string kind, string keepSetHash, int protocolLevel,
        CancellationToken cancellationToken) =>
      inner.NoteHeardAsync(serviceName, kind, keepSetHash, protocolLevel, cancellationToken);

    public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) =>
      FailLoads ? throw new InvalidOperationException("the database is unavailable") : inner.LoadAsync(cancellationToken);

    public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) => inner.RetireAsync(serviceName, cancellationToken);
    public Task RecordIntegrityLevelAsync(string serviceName, int level, CancellationToken cancellationToken) =>
      inner.RecordIntegrityLevelAsync(serviceName, level, cancellationToken);
  }

  /// <summary>Counts warnings.</summary>
  private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<AddressedDeliveryHandshake> {
    public int Warnings { get; private set; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) {
        Warnings++;
      }
    }
  }

  [Test]
  public async Task Handshake_RequiresEveryDependencyAsync() {
    var time = new FakeTimeProvider();
    var store = new InMemoryConsumerDirectoryStore(time);
    var options = Options.Create(new AddressedDeliveryOptions());
    var metrics = new AddressedDeliveryMetrics(new TestMeterFactory());
    var directory = new ConsumerDirectory(store, options, time, NullMessageTypeCatalog.Instance, metrics, NullLogger<ConsumerDirectory>.Instance);
    var instance = new ServiceInstanceProvider(Guid.NewGuid(), "orders", "host", 1);
    var signals = new RecordingSignalBus();
    static KeepSet keepSet() => KeepSet.Create([], []);
    AddressedDeliveryHandshake make(int skip) => new(
      skip == 0 ? null! : directory, skip == 1 ? null! : store, skip == 2 ? null! : new Wire(), skip == 3 ? null! : instance,
      skip == 4 ? null! : keepSet, skip == 5 ? null! : signals, skip == 6 ? null! : options, skip == 7 ? null! : time,
      skip == 8 ? null! : metrics, skip == 9 ? null! : NullLogger<AddressedDeliveryHandshake>.Instance);
    for (var i = 0; i < 10; i++) {
      var skip = i;
      await Assert.That(() => make(skip)).Throws<ArgumentNullException>();
    }
    using var handshake = make(-1);
    await Assert.That(async () => await handshake.HandleAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(async () => await handshake.RetireAsync(" ", CancellationToken.None)).Throws<ArgumentException>();
  }

  // ── #3067: the integrity capability rides the hello ───────────────────────────────────────────────────────────

  /// <summary>
  /// A service announces, in its hello and in each reply to one, the integrity capability its driver registered: level 1,
  /// "names composite child ids on request". A service whose driver registered none announces nothing (level 0).
  /// </summary>
  [Test]
  public async Task Hello_AndHere_CarryTheIntegrityLevelTheServiceRegistered_AndNoneWithoutARegistrationAsync() {
    var orders = _service("Orders", [_placed], integrityLevel: IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS);
    var billing = _service("Billing", [_shipped]);
    orders.Wire.Peers.Add(billing);
    billing.Wire.Peers.Add(orders);

    await orders.Handshake.AnnounceAsync(to: null, CancellationToken.None);

    await Assert.That(orders.Wire.Of<AddressedDeliveryHello>().Single().IntegrityLevel).IsEqualTo(IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS);
    await Assert.That(billing.Wire.Of<AddressedDeliveryHere>()[0].IntegrityLevel).IsEqualTo(IntegrityCapability.NONE)
      .Because("a service whose driver registered no capability announces none");
  }

  /// <summary>
  /// The receiver records each sender's announced level, as it understands it: a hello or a reply, the latest one heard,
  /// clamped to the highest level this release knows. A message without the field (an older release) records none, so its
  /// origin is never asked for ids.
  /// </summary>
  [Test]
  public async Task AHelloOrAReply_RecordsTheSendersLevel_TheLatestHeard_AndAMissingOneAsNoneAsync() {
    var consumer = _service("Consumer", [_placed]);
    var stream = AddressedDeliveryControlTopic.StreamFor("Origin");

    await consumer.Handshake.HandleAsync(new AddressedDeliveryHello {
      StreamId = stream,
      Sender = "Origin",
      KeepSetHash = "h1",
      IntegrityLevel = IntegrityCapability.MAX + 4,
    }, CancellationToken.None);
    var clamped = consumer.Store.IntegrityLevelOf("Origin");
    await consumer.Handshake.HandleAsync(new AddressedDeliveryHere {
      StreamId = stream,
      Sender = "Origin",
      Recipient = "Consumer",
      KeepSetHash = "h1",
    }, CancellationToken.None);
    var older = consumer.Store.IntegrityLevelOf("origin");

    await Assert.That(clamped).IsEqualTo(IntegrityCapability.MAX).Because("a level above what this release knows reads as the highest it knows");
    await Assert.That(older).IsEqualTo(IntegrityCapability.NONE)
      .Because("the latest heard wins, and a reply without the field is an older copy's: not announced");
    await Assert.That(consumer.Store.IntegrityLevelOf("never-heard")).IsEqualTo(IntegrityCapability.NONE);
  }

  [Test]
  public async Task IntegrityCapability_Negotiate_ClampsToWhatThisReleaseKnowsAsync() {
    await Assert.That(IntegrityCapability.Negotiate(-1)).IsEqualTo(IntegrityCapability.NONE);
    await Assert.That(IntegrityCapability.Negotiate(0)).IsEqualTo(IntegrityCapability.NONE);
    await Assert.That(IntegrityCapability.Negotiate(1)).IsEqualTo(IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS);
    await Assert.That(IntegrityCapability.Negotiate(int.MaxValue)).IsEqualTo(IntegrityCapability.MAX);
  }

  /// <summary>
  /// #3264: level 2 is the origin that sets aside a legacy composite child the asker also holds under the origin's own id
  /// (#3242), so the twin's siblings can be placed. A consumer tells its answers apart from a level 1 origin's by it, so this
  /// release knows it, and every earlier level reads as before.
  /// </summary>
  [Test]
  public async Task IntegrityCapability_KnowsTheLevelThatSetsALegacyTwinAside_AboveTheOneThatNamesIdsAsync() {
    await Assert.That(IntegrityCapability.Negotiate(2)).IsEqualTo(2)
      .Because("a level 2 announcement is read as level 2, not clamped to the level that names ids");
    await Assert.That(IntegrityCapability.Negotiate(int.MaxValue)).IsEqualTo(2).Because("the highest level this release knows");
    await Assert.That(IntegrityCapability.Negotiate(1)).IsEqualTo(IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS)
      .Because("an earlier level keeps its meaning");
  }

  /// <summary>
  /// #3087: the one source of this instance's level, read the same way by the hello, the answers it sends and its
  /// heartbeat: the level its driver registered, negotiated; none without a registration.
  /// </summary>
  [Test]
  public async Task IntegrityCapability_LevelOf_IsTheRegisteredLevelNegotiated_AndNoneWithoutOneAsync() {
    await Assert.That(IntegrityCapability.LevelOf(null)).IsEqualTo(IntegrityCapability.NONE);
    await Assert.That(IntegrityCapability.LevelOf(new IntegrityCapabilityAnnouncement(IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS)))
      .IsEqualTo(IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS);
    await Assert.That(IntegrityCapability.LevelOf(new IntegrityCapabilityAnnouncement(int.MaxValue))).IsEqualTo(IntegrityCapability.MAX);
  }
}
