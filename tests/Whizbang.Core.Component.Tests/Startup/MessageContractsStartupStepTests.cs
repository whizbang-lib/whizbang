// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Workers;

namespace Whizbang.Core.Tests.Startup;

/// <summary>#3375: an instance records which message contracts it has before it serves, or that it can't tell.</summary>
/// <docs>operations/startup/rolling-upgrades#the-same-message-contracts</docs>
/// <code-under-test>src/Whizbang.Core/Startup/MessageContractsStartupStep.cs</code-under-test>
public class MessageContractsStartupStepTests {
  private sealed class RecordingCoordinator(bool hasRow) : NoOpWorkCoordinator, IWorkCoordinator {
    public List<(Guid Instance, string? Fingerprint)> Recorded { get; } = [];
    public Task<bool> RecordMessageContractsAsync(Guid instanceId, string? fingerprint, CancellationToken cancellationToken = default) {
      Recorded.Add((instanceId, fingerprint));
      return Task.FromResult(hasRow);
    }
  }

  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [new(typeof(MessageContractsStartupStepTests), "Shop.Message", "event", null)];
  }

  private static (MessageContractsStartupStep Step, Guid Instance) _step(IWorkCoordinator? coordinator, bool withCatalog) {
    var instance = new ServiceInstanceProvider(Guid.CreateVersion7(), "svc", "host", 1);
    var services = new ServiceCollection().AddSingleton<IServiceInstanceProvider>(instance);
    if (coordinator is not null) {
      services.AddScoped(_ => coordinator);
    }
    if (withCatalog) {
      services.AddSingleton<IMessageTypeCatalog>(new Catalog());
    }
    return (new(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()), instance.InstanceId);
  }

  [Test]
  public async Task AStart_RecordsItsContractsAsync() {
    MessageContracts.Registered.RegisterLocks(typeof(MessageContractsStartupStepTests).Assembly, "locks");
    var coordinator = new RecordingCoordinator(hasRow: true);
    var (step, instance) = _step(coordinator, withCatalog: true);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(coordinator.Recorded).IsEquivalentTo([(instance, MessageContracts.Registered.FingerprintOf(new Catalog()))]);
    await Assert.That(coordinator.Recorded[0].Fingerprint).IsNotNull();
  }

  [Test]
  [Arguments(true, "no messages to compare")]
  [Arguments(false, "no row yet")]
  public async Task AStartThatCanNotTell_RecordsThat_AndSaysWhyAsync(bool hasRow, string because) {
    var coordinator = new RecordingCoordinator(hasRow);
    var (step, instance) = _step(coordinator, withCatalog: false);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Recorded).IsEquivalentTo([(instance, (string?)null)]).Because("a value from an earlier start must not stay");
    await Assert.That(report.ToString()).Contains(because);
  }

  private sealed class CatalogWithAnUnlockedAssembly : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(MessageContractsStartupStepTests), "Shop.Message", "event", null),
      new(typeof(System.Text.StringBuilder), "Elsewhere.Message", "event", null),
    ];
  }

  /// <summary>One assembly without locks is enough for nothing to be known, and its name is what there is to act on.</summary>
  [Test]
  public async Task AnAssemblyWithoutLocks_IsNamedAsync() {
    MessageContracts.Registered.RegisterLocks(typeof(MessageContractsStartupStepTests).Assembly, "locks");
    var coordinator = new RecordingCoordinator(hasRow: true);
    var services = new ServiceCollection().AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "svc", "host", 1))
      .AddScoped<IWorkCoordinator>(_ => coordinator).AddSingleton<IMessageTypeCatalog>(new CatalogWithAnUnlockedAssembly());

    var report = await new MessageContractsStartupStep(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()).ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Recorded.Single().Fingerprint).IsNull();
    await Assert.That(report.Reason!).StartsWith("System.Private.CoreLib has messages without contract locks");
  }

  [Test]
  public async Task AHostWithoutAStore_SkipsItAsync() =>
    await Assert.That((await _step(null, withCatalog: true).Step.ExecuteAsync(CancellationToken.None)).Outcome).IsEqualTo(StartupStepOutcome.Skipped);

  [Test]
  public async Task ItRuns_OnEveryInstance_BeforeItIsReadyAsync() {
    var descriptor = _step(null, withCatalog: false).Step.Descriptor;

    await Assert.That(descriptor.DependsOn).IsEquivalentTo([FrameworkStartupSteps.MIGRATE]);
    await Assert.That(descriptor.RequiredCapability).IsEqualTo(StartupCapabilities.EVERY_INSTANCE);
    await Assert.That(descriptor.Blocking).IsTrue();
  }
}
