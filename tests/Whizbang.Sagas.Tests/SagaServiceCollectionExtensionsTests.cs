// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Sagas;
using Whizbang.Sagas.Observability;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Locks <c>AddWhizbangSagas</c> DI registrations and the namespace
/// configuration path. The namespace override is the principal
/// migration mechanism for consumers with pre-existing per-item streams
/// (a consumer migration story); these tests pin that the override
/// actually takes effect on <see cref="SagaItemStreams.AppDefaultNamespace"/>
/// and that registered services round-trip cleanly.
/// </summary>
[Category("Unit")]
[Category("Saga")]
[NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
public class SagaServiceCollectionExtensionsTests {

  // Each test starts with no namespace registered and puts back what was there, so a registration it
  // makes is the process's first and later tests do not inherit it.

  [Test]
  public async Task AddWhizbangSagas_NoConfigure_LeavesAppDefaultNamespaceAtFactoryDefaultAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddWhizbangSagas();

    await Assert.That(SagaItemStreams.AppDefaultNamespace)
      .IsEqualTo(SagaItemStreams.DefaultNamespace)
      .Because("Calling AddWhizbangSagas without a configure callback must not alter the namespace: fresh consumers get Whizbang's default unchanged.");
  }

  [Test]
  public async Task AddWhizbangSagas_WithCustomNamespace_AppliesItToAppDefaultNamespaceAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var custom = Guid.Parse("0b36f8d4-3884-4c3c-b92b-fc6ec74775ea");

    var services = new ServiceCollection();
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddWhizbangSagas(opts => opts.PerItemStreamNamespace = custom);

    await Assert.That(SagaItemStreams.AppDefaultNamespace).IsEqualTo(custom)
      .Because("The configured namespace must take effect immediately so every subsequent SagaItemStreams.Of(sagaId, itemId) call uses the consumer's value. This is the consumer migration story: one line at startup, no per-saga attribute pollution.");
  }

  [Test]
  public async Task AddWhizbangSagas_RegistersSagaOptionsAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var custom = Guid.Parse("0b36f8d4-3884-4c3c-b92b-fc6ec74775ea");

    var services = new ServiceCollection();
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddWhizbangSagas(opts => opts.PerItemStreamNamespace = custom);

    var sp = services.BuildServiceProvider();
    var opts = sp.GetRequiredService<SagaOptions>();

    await Assert.That(opts.PerItemStreamNamespace).IsEqualTo(custom)
      .Because("SagaOptions is the resolvable representation of the configured values; services depending on it must see the configured namespace.");
  }

  [Test]
  public async Task AddWhizbangSagas_RegistersSagaMetricsAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddWhizbangSagas();

    var sp = services.BuildServiceProvider();
    var metrics = sp.GetRequiredService<SagaMetrics>();

    await Assert.That(metrics).IsNotNull()
      .Because("SagaMetrics is the standard observability surface every saga emits into; if it's not registered, every consumer would silently lose telemetry.");
  }

  /// <summary>
  /// A consumer's own saga emitter, registered before <c>AddWhizbangSagas</c>, is the one saga services
  /// get; the framework's dispatcher-backed emitter is only the default.
  /// </summary>
  [Test]
  public async Task AddWhizbangSagas_ConsumerEmitterRegisteredFirst_IsKeptAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var consumerEmitter = new ConsumerEmitter();
    var services = new ServiceCollection();
    services.AddSingleton<Whizbang.Sagas.Services.ISagaEventEmitter>(consumerEmitter);
    services.AddWhizbangSagas();

    await using var sp = services.BuildServiceProvider();
    await using var scope = sp.CreateAsyncScope();

    await Assert.That(scope.ServiceProvider.GetRequiredService<Whizbang.Sagas.Services.ISagaEventEmitter>()).IsSameReferenceAs(consumerEmitter)
      .Because("registering the framework default over it silently replaced the consumer's emitter");
  }

  /// <summary>With no emitter of the consumer's own, saga services publish through the dispatcher.</summary>
  [Test]
  public async Task AddWhizbangSagas_NoEmitterRegistered_RegistersTheDispatcherBackedOneAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddSingleton<Whizbang.Core.IDispatcher>(new RecordingDispatcher());
    services.AddWhizbangSagas();
    await using var sp = services.BuildServiceProvider();
    await using var scope = sp.CreateAsyncScope();

    var emitter = scope.ServiceProvider.GetRequiredService<Whizbang.Sagas.Services.ISagaEventEmitter>();

    await Assert.That(emitter).IsTypeOf<Whizbang.Sagas.Services.DispatcherSagaEventEmitter>();
    await Assert.That(services.Single(d => d.ServiceType == typeof(Whizbang.Sagas.Services.ISagaEventEmitter)).Lifetime)
      .IsEqualTo(ServiceLifetime.Scoped);
  }

  /// <summary>
  /// With no dispatcher there is no default emitter, so code that asks whether there is one is told no instead of
  /// failing (#3441). The dispatcher may be registered after the sagas are.
  /// </summary>
  [Test]
  public async Task AddWhizbangSagas_NoDispatcher_HasNoEmitter_AndOneRegisteredLaterBringsItAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    await using (var without = services.BuildServiceProvider()) {
      await using var scope = without.CreateAsyncScope();
      await Assert.That(scope.ServiceProvider.GetService<Whizbang.Sagas.Services.ISagaEventEmitter>()).IsNull();
    }

    services.AddSingleton<Whizbang.Core.IDispatcher>(new RecordingDispatcher());
    await using var with = services.BuildServiceProvider();
    await using var withScope = with.CreateAsyncScope();

    await Assert.That(withScope.ServiceProvider.GetService<Whizbang.Sagas.Services.ISagaEventEmitter>()).IsNotNull();
  }

  /// <summary>
  /// A saga service cannot run without an emitter, so resolving one in a host with no dispatcher still fails, and the
  /// message says what is missing (#3441).
  /// </summary>
  [Test]
  public async Task SagaService_NoDispatcherAndNoEmitter_FailsNamingTheDispatcherAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSagaService<SagaRegistrationDefaultsTests.HandWrittenSaga>(SagaRegistrationDefaultsTests.HandWrittenSaga.NAME, TimeSpan.FromHours(1));
    await using var sp = services.BuildServiceProvider();
    await using var scope = sp.CreateAsyncScope();

    var thrown = await Assert.That(() => scope.ServiceProvider.GetRequiredService<SagaRegistrationDefaultsTests.HandWrittenSaga>())
      .ThrowsExactly<ArgumentNullException>();

    await Assert.That(thrown!.ParamName).IsEqualTo("emitter");
    await Assert.That(thrown.Message).Contains(nameof(Whizbang.Core.IDispatcher));
  }

  private sealed class ConsumerEmitter : Whizbang.Sagas.Services.ISagaEventEmitter {
    public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : Whizbang.Core.IEvent => Task.CompletedTask;
    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken)
      where TEvent : Whizbang.Core.IEvent => Task.FromResult(true);
  }

  [Test]
  public async Task AddWhizbangSagas_NullServices_ThrowsAsync() {
    await Assert.That(() => ((IServiceCollection)null!).AddWhizbangSagas())
      .ThrowsExactly<ArgumentNullException>();
  }
}
