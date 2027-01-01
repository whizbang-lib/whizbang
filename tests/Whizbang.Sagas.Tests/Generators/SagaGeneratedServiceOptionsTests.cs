// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Sagas;
using Whizbang.Sagas.Observability;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests.Generators;

/// <summary>
/// A service a <c>[Saga]</c> declaration generates is built from the host's registered <see cref="SagaOptions"/>, as a
/// hand-written one given them is: every <c>Whizbang:Sagas</c> setting, the late-item counter and the run-state memory
/// the refusal gate keeps reach it, and every instance the container builds shares them (#2736).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
[Category("Generator")]
[NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
public class SagaGeneratedServiceOptionsTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// Two generated service instances, from two scopes of one host, share one run-state memory and trust an open answer
  /// for the host's configured <c>RunStateCacheTtl</c>, not the default 2 seconds.
  /// </summary>
  [Test]
  public async Task GeneratedService_FromTheHost_SharesItsRunStateMemoryAndConfiguredTtlAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var (provider, emitter, clock) = _build(new() { ["Whizbang:Sagas:RunStateCacheTtl"] = "00:10:00" });
    await using var _ = provider;
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    using (var first = provider.CreateScope()) {
      var svc = first.ServiceProvider.GetRequiredService<GeneratorTestDefaultSaga.Service>();
      await svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None);
    }
    clock.Advance(TimeSpan.FromMinutes(5));
    using (var second = provider.CreateScope()) {
      var svc = second.ServiceProvider.GetRequiredService<GeneratorTestDefaultSaga.Service>();
      await svc.UpdateItemAsync(ctx, "b", SagaItemState.Running, null, CancellationToken.None);
    }

    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(1)
      .Because("the second instance answers from the open state the first one read, five minutes inside the host's ten-minute TTL");
  }

  /// <summary>
  /// A generated service cancels with the host's configured <c>CanceledRunQuietPeriod</c>, and counts a late item on
  /// the host's <c>whizbang.sagas.items_after_final</c>.
  /// </summary>
  [Test]
  public async Task GeneratedService_FromTheHost_UsesItsQuietPeriodAndCountsLateItemsAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var (provider, emitter, _) = _build(new() { ["Whizbang:Sagas:CanceledRunQuietPeriod"] = "00:05:00" });
    await using var _ = provider;
    var metrics = provider.GetRequiredService<SagaMetrics>();
    var counted = new List<long>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument, metrics.ItemsAfterFinal.Instrument)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => counted.Add(value));
    listener.Start();
    using var scope = provider.CreateScope();
    var svc = scope.ServiceProvider.GetRequiredService<GeneratorTestDefaultSaga.Service>();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);
    await Assert.That(() => svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();
    listener.RecordObservableInstruments();

    var tick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(emitter.Scheduled[tick]).IsEqualTo(_start + TimeSpan.FromMinutes(5))
      .Because("the close is armed the host's quiet period ahead, not the default 30 seconds");
    await Assert.That(counted.Sum()).IsEqualTo(1L).Because("the late item is counted on the host's metrics");
  }

  /// <summary>
  /// A generated service cannot be built without options: a null is refused rather than quietly replaced by defaults.
  /// </summary>
  [Test]
  public async Task GeneratedService_WithoutOptions_ThrowsAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(_start)));

    var thrown = await Assert.That(() => new GeneratorTestDefaultSaga.Service(emitter, null!, NullLogger<GeneratorTestDefaultSaga.Service>.Instance))
      .ThrowsExactly<ArgumentNullException>();

    await Assert.That(thrown!.ParamName).IsEqualTo("options");
  }

  private static (ServiceProvider Provider, ClaimTableEmitter Emitter, ManualClock Clock) _build(Dictionary<string, string?> settings) {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddSingleton<ISagaEventEmitter>(emitter);
    services.AddWhizbangSagas(options => options.TimeProvider = clock);
    services.AddGeneratorTestDefaultSaga();
    return (services.BuildServiceProvider(), emitter, clock);
  }
}
