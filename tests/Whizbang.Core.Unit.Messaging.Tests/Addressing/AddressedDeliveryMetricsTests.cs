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
/// advertisements published and received, and whether the directory is settled and how many entries it holds.
/// </summary>
public class AddressedDeliveryMetricsTests {
  [Test]
  public async Task Stamped_HasASeriesPerReason_AndCountsEachStampAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new AddressedDeliveryMetrics(factory);
    using var collector = new MetricCollector<long>(factory.Created.Single(), "whizbang.addressed.stamped");

    metrics.CountStamped(AddressedStampReason.Addressed);
    metrics.CountStamped(AddressedStampReason.Addressed);
    metrics.CountStamped(AddressedStampReason.Stalled);
    collector.RecordObservableInstruments();

    var latest = collector.GetMeasurementSnapshot().GroupBy(m => (string)m.Tags[AddressedDeliveryMetrics.REASON_TAG]!)
      .ToDictionary(g => g.Key, g => g.Last().Value);
    await Assert.That(latest.Keys).IsEquivalentTo(["addressed", "cold", "warming_up", "stalled", "framework", "unknown_type", "disabled"]);
    await Assert.That(latest["addressed"]).IsEqualTo(2);
    await Assert.That(latest["stalled"]).IsEqualTo(1);
    await Assert.That(latest["cold"]).IsEqualTo(0);
    await Assert.That(metrics.StampedCount(AddressedStampReason.Addressed)).IsEqualTo(2);
    await Assert.That(() => new AddressedDeliveryMetrics(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task DirectoryGauges_ReportTheEntriesAndWhetherItIsSettledAsync() {
    using var factory = new TestMeterFactory();
    var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var directory = new ConsumerDirectory(new InMemoryConsumerDirectoryStore(time),
      Microsoft.Extensions.Options.Options.Create(new AddressedDeliveryOptions()), time, NullMessageTypeCatalog.Instance,
      new AddressedDeliveryMetrics(factory), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsumerDirectory>.Instance,
      Whizbang.Core.Signals.NullSignalBus.Instance);
    var meter = factory.Created.Single();
    await directory.ReloadAsync(CancellationToken.None);
    var stalled = _read(meter, "whizbang.addressed.directory_settled");
    _ = await directory.ReceiveAsync(Advertisement("billing", 1, Wire<AddressedOrderPlaced>()), CancellationToken.None);

    await Assert.That(stalled).IsEqualTo(0);
    await Assert.That(_read(meter, "whizbang.addressed.directory_settled")).IsEqualTo(1);
    await Assert.That(_read(meter, "whizbang.addressed.directory_entries")).IsEqualTo(1);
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
