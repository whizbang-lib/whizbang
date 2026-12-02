// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Sagas;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// #1014: <see cref="SagaOptions"/> binds from <c>Whizbang:Sagas</c>, so the watchdog and the
/// stranded-saga sweep can be tuned at deploy time. The per-item stream namespace is the exception:
/// it is stream identity, fixed when the sagas are registered, and never read from configuration.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/SagaServiceCollectionExtensions.cs</code-under-test>
/// <docs>operations/configuration/configuration-reference</docs>
[Category("Unit")]
[Category("Saga")]
[NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
public class SagaOptionsConfigurationBindingTests {

  private static ServiceProvider _build(Dictionary<string, string?> settings, Action<SagaOptions>? configure = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddWhizbangSagas(configure);
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task EveryKeyBindsAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    await using var provider = _build(new() {
      ["Whizbang:Sagas:MinWatchdogDelay"] = "00:00:10",
      ["Whizbang:Sagas:MaxWatchdogDelay"] = "01:00:00",
      ["Whizbang:Sagas:WatchdogSafetyMargin"] = "00:00:05",
      ["Whizbang:Sagas:MaxConsecutiveStalls"] = "9",
      ["Whizbang:Sagas:StallBackoffMultiplier"] = "1.5",
      ["Whizbang:Sagas:StrandedSagaIdleGuard"] = "00:10:00",
      ["Whizbang:Sagas:StrandedSagaRearmInterval"] = "00:20:00",
      ["Whizbang:Sagas:ClaimRetention"] = "3.00:00:00",
      ["Whizbang:Sagas:ClosingSummaryFailureLimit"] = "25",
      ["Whizbang:Sagas:RunStateCacheTtl"] = "00:00:07",
      ["Whizbang:Sagas:CanceledRunQuietPeriod"] = "00:01:30",
    });

    var options = provider.GetRequiredService<SagaOptions>();

    await Assert.That(options.MinWatchdogDelay).IsEqualTo(TimeSpan.FromSeconds(10));
    await Assert.That(options.MaxWatchdogDelay).IsEqualTo(TimeSpan.FromHours(1));
    await Assert.That(options.WatchdogSafetyMargin).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(options.MaxConsecutiveStalls).IsEqualTo(9);
    await Assert.That(options.StallBackoffMultiplier).IsEqualTo(1.5);
    await Assert.That(options.StrandedSagaIdleGuard).IsEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(options.StrandedSagaRearmInterval).IsEqualTo(TimeSpan.FromMinutes(20));
    await Assert.That(options.ClaimRetention).IsEqualTo(TimeSpan.FromDays(3));
    await Assert.That(options.ClosingSummaryFailureLimit).IsEqualTo(25);
    await Assert.That(options.RunStateCacheTtl).IsEqualTo(TimeSpan.FromSeconds(7));
    await Assert.That(options.CanceledRunQuietPeriod).IsEqualTo(TimeSpan.FromSeconds(90));
    await Assert.That(options.Metrics).IsNotNull().Because("the host's saga metrics reach the services given its options");
  }

  /// <summary>A canceled run closes after 30 quiet seconds by default; zero is allowed and a negative period is refused.</summary>
  [Test]
  public async Task CanceledRunQuietPeriod_DefaultsToThirtySeconds_AndMustNotBeNegativeAsync() {
    await Assert.That(new SagaOptions().CanceledRunQuietPeriod).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(new SagaOptions { CanceledRunQuietPeriod = TimeSpan.Zero }.CanceledRunQuietPeriod).IsEqualTo(TimeSpan.Zero);
    await Assert.That(() => new SagaOptions { CanceledRunQuietPeriod = TimeSpan.FromTicks(-1) }).ThrowsExactly<ArgumentOutOfRangeException>();
  }

  /// <summary>A host with no metrics registered still resolves its saga options, without metrics.</summary>
  [Test]
  public async Task NoMetricsRegistered_OptionsResolveWithoutThemAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<SagaOptions>().Metrics).IsNull();
  }

  /// <summary>
  /// The refusal gate trusts an open answer for 2 seconds by default; zero is allowed (read every call) and a negative
  /// duration is refused.
  /// </summary>
  [Test]
  public async Task RunStateCacheTtl_DefaultsToTwoSeconds_AndMustNotBeNegativeAsync() {
    await Assert.That(new SagaOptions().RunStateCacheTtl).IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(new SagaOptions { RunStateCacheTtl = TimeSpan.Zero }.RunStateCacheTtl).IsEqualTo(TimeSpan.Zero);
    await Assert.That(() => new SagaOptions { RunStateCacheTtl = TimeSpan.FromTicks(-1) }).ThrowsExactly<ArgumentOutOfRangeException>();
  }

  /// <summary>
  /// The closing event names at most 1,000 failed items by default, and the limit cannot be set to zero or
  /// below: the event always names the first failures it can.
  /// </summary>
  [Test]
  public async Task ClosingSummaryFailureLimit_DefaultsTo1000_AndMustBePositiveAsync() {
    await Assert.That(new SagaOptions().ClosingSummaryFailureLimit).IsEqualTo(1000);
    await Assert.That(() => new SagaOptions { ClosingSummaryFailureLimit = 0 }).ThrowsExactly<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task ConfigurationOverridesCode_AndCodeSurvivesAbsentKeysAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    await using var provider = _build(new() {
      ["Whizbang:Sagas:MaxConsecutiveStalls"] = "2",
    }, o => {
      o.MaxConsecutiveStalls = 7;
      o.MinWatchdogDelay = TimeSpan.FromSeconds(3);
    });

    var options = provider.GetRequiredService<SagaOptions>();

    await Assert.That(options.MaxConsecutiveStalls).IsEqualTo(2);
    await Assert.That(options.MinWatchdogDelay).IsEqualTo(TimeSpan.FromSeconds(3));
  }

  [Test]
  public async Task PerItemStreamNamespace_IsNeverReadFromConfigurationAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var code = Guid.Parse("0b36f8d4-3884-4c3c-b92b-fc6ec74775ea");
    await using var provider = _build(new() {
      ["Whizbang:Sagas:PerItemStreamNamespace"] = "11111111-1111-1111-1111-111111111111",
    }, o => o.PerItemStreamNamespace = code);

    var options = provider.GetRequiredService<SagaOptions>();

    await Assert.That(options.PerItemStreamNamespace).IsEqualTo(code)
      .Because("the namespace is stream identity; a configuration key changing it would re-route every per-item stream");
    await Assert.That(SagaItemStreams.AppDefaultNamespace).IsEqualTo(code);
  }

  [Test]
  public async Task NoConfigurationRegistered_ResolvesDefaultsAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<SagaOptions>().MaxConsecutiveStalls).IsEqualTo(4);
  }
}
