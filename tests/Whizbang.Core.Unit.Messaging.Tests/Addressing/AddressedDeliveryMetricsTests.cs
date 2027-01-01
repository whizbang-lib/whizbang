// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: addressed delivery's instruments: what was stamped and why (one series per reason, present at zero), the
/// handshake messages sent and received, the drift the checkpoint found, and whether the directory is settled and how
/// many entries it holds.
/// </summary>
public class AddressedDeliveryMetricsTests {
  [Test]
  public async Task Stamped_HasASeriesPerReason_AndCountsEachStampAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new AddressedDeliveryMetrics(factory);
    using var collector = new MetricCollector<long>(factory.Created.Single(), "whizbang.addressed.stamped");

    metrics.CountStamped(AddressedStampReason.Addressed);
    metrics.CountStamped(AddressedStampReason.Addressed);
    metrics.CountStamped(AddressedStampReason.WarmingUp);
    collector.RecordObservableInstruments();

    var latest = collector.GetMeasurementSnapshot().GroupBy(m => (string)m.Tags[AddressedDeliveryMetrics.REASON_TAG]!)
      .ToDictionary(g => g.Key, g => g.Last().Value);
    await Assert.That(latest.Keys).IsEquivalentTo(["addressed", "cold", "warming_up", "framework", "unknown_type", "disabled"]);
    await Assert.That(latest["addressed"]).IsEqualTo(2);
    await Assert.That(latest["warming_up"]).IsEqualTo(1);
    await Assert.That(latest["cold"]).IsEqualTo(0);
    await Assert.That(metrics.StampedCount(AddressedStampReason.Addressed)).IsEqualTo(2);
    await Assert.That(() => new AddressedDeliveryMetrics(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task DirectoryGauges_ReportTheEntriesAndWhetherItIsSettledAsync() {
    using var factory = new TestMeterFactory();
    var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var store = new InMemoryConsumerDirectoryStore(time);
    var directory = new ConsumerDirectory(store,
      Microsoft.Extensions.Options.Options.Create(new AddressedDeliveryOptions()), time, NullMessageTypeCatalog.Instance,
      new AddressedDeliveryMetrics(factory), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsumerDirectory>.Instance);
    var meter = factory.Created.Single();
    var cold = _read(meter, "whizbang.addressed.directory_settled");
    _ = await store.RecordEntryAsync(Entry("billing", "hb", Wire<AddressedOrderPlaced>()), CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);

    await Assert.That(cold).IsEqualTo(0);
    await Assert.That(_read(meter, "whizbang.addressed.directory_settled")).IsEqualTo(1);
    await Assert.That(_read(meter, "whizbang.addressed.directory_entries")).IsEqualTo(1);
  }

  [Test]
  public async Task Handshake_HasASeriesPerKindAndOutcome_AndCountsDriftAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new AddressedDeliveryMetrics(factory);
    using var sent = new MetricCollector<long>(factory.Created.Single(), "whizbang.addressed.handshake.sent");
    using var received = new MetricCollector<long>(factory.Created.Single(), "whizbang.addressed.handshake.received");
    using var drift = new MetricCollector<long>(factory.Created.Single(), "whizbang.addressed.drift_detected");

    metrics.CountSent(new AddressedDeliveryHello { StreamId = Guid.Empty, Sender = "a", KeepSetHash = "h" });
    metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_HANDLED);
    metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_INCOMPATIBLE);
    metrics.CountReceived(AddressedDeliveryMetrics.OUTCOME_INCOMPATIBLE);
    metrics.CountDrift();
    sent.RecordObservableInstruments();
    received.RecordObservableInstruments();
    drift.RecordObservableInstruments();

    var bySent = sent.GetMeasurementSnapshot().GroupBy(m => (string)m.Tags[AddressedDeliveryMetrics.KIND_TAG]!).ToDictionary(g => g.Key, g => g.Last().Value);
    var byOutcome = received.GetMeasurementSnapshot().GroupBy(m => (string)m.Tags[AddressedDeliveryMetrics.OUTCOME_TAG]!).ToDictionary(g => g.Key, g => g.Last().Value);
    await Assert.That(bySent.Keys).IsEquivalentTo(["hello", "here", "keep_set", "retired", "retirement_applied"]);
    await Assert.That(bySent["hello"]).IsEqualTo(1);
    await Assert.That(byOutcome.Keys).IsEquivalentTo(["handled", "own", "not_addressed", "incompatible", "unreadable"]);
    await Assert.That(byOutcome["incompatible"]).IsEqualTo(2);
    await Assert.That(metrics.ReceivedCount("handled")).IsEqualTo(1);
    var drifted = drift.GetMeasurementSnapshot();
    await Assert.That(drifted[drifted.Count - 1].Value).IsEqualTo(1);
    await Assert.That(metrics.DriftDetectedCount).IsEqualTo(1);
    await Assert.That(AddressedDeliveryMetrics.KindOf(new AddressedDeliveryHere { StreamId = Guid.Empty, Sender = "a", Recipient = "b", KeepSetHash = "h" })).IsEqualTo("here");
    await Assert.That(AddressedDeliveryMetrics.KindOf(new AddressedDeliveryKeepSet { StreamId = Guid.Empty, Sender = "a", KeepSet = new AddressedKeepSet { Hash = "h", Generation = 1 } })).IsEqualTo("keep_set");
    await Assert.That(AddressedDeliveryMetrics.KindOf(new AddressedDeliveryRetired { StreamId = Guid.Empty, Sender = "a", RetirementId = Guid.Empty, ServiceName = "s" })).IsEqualTo("retired");
    await Assert.That(AddressedDeliveryMetrics.KindOf(new AddressedDeliveryRetirementApplied { StreamId = Guid.Empty, Sender = "a", Recipient = "b", RetirementId = Guid.Empty, ServiceName = "s" })).IsEqualTo("retirement_applied");
  }

  [Test]
  public async Task ReasonTag_IsSnakeCasePerReasonAsync() {
    await Assert.That(AddressedDeliveryMetrics.ReasonTag(AddressedStampReason.WarmingUp)).IsEqualTo("warming_up");
    await Assert.That(AddressedDeliveryMetrics.ReasonTag(AddressedStampReason.UnknownType)).IsEqualTo("unknown_type");
    await Assert.That(AddressedDeliveryMetrics.ReasonTag(AddressedStampReason.Framework)).IsEqualTo("framework");
    await Assert.That(AddressedDeliveryMetrics.ReasonTag(AddressedStampReason.Cold)).IsEqualTo("cold");
    await Assert.That(AddressedDeliveryMetrics.ReasonTag(AddressedStampReason.Disabled)).IsEqualTo("disabled");
  }

  /// <summary>Reads the latest value of one observable gauge of one meter.</summary>
  private static int _read(Meter meter, string instrument) {
    var value = -1;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (published, l) => {
      if (ReferenceEquals(published.Meter, meter) && published.Name == instrument) {
        l.EnableMeasurementEvents(published);
      }
    };
    listener.SetMeasurementEventCallback<int>((_, measurement, _, _) => value = measurement);
    listener.Start();
    listener.RecordObservableInstruments();
    return value;
  }
}
