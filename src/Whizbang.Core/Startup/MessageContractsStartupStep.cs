// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Startup;

/// <summary>
/// Records which message contracts this instance has (#3375), before it serves: an older instance that starts while this one does
/// stands down for its version unless the two have the same.
/// </summary>
/// <docs>operations/startup/rolling-upgrades#the-same-message-contracts</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Startup/MessageContractsStartupStepTests.cs</tests>
internal sealed class MessageContractsStartupStep(IServiceScopeFactory scopeFactory) : IStartupStep {
  private readonly IServiceScopeFactory _scopeFactory = scopeFactory;

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() {
    Name = FrameworkStartupSteps.MESSAGE_CONTRACTS,
    DependsOn = [FrameworkStartupSteps.MIGRATE],
  };

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    if (services.GetService<IWorkCoordinator>() is not { } workCoordinator || services.GetService<IServiceInstanceProvider>() is not { } instance) {
      return new StartupStepReport(StartupStepOutcome.Skipped, "no work coordinator or no instance identity is registered");
    }
    var catalog = services.GetService<IMessageTypeCatalog>();
    var fingerprint = MessageContracts.Registered.FingerprintOf(catalog);
    var recorded = await workCoordinator.RecordMessageContractsAsync(instance.InstanceId, fingerprint, cancellationToken).ConfigureAwait(false);
    return new StartupStepReport(StartupStepOutcome.Completed, (recorded, fingerprint) switch {
      (false, _) => "this instance has no row yet, so an older one goes by the version",
      (_, null) when MessageContracts.Registered.WithoutLocks(catalog) is { Count: > 0 } without =>
        $"{string.Join(", ", without)} has messages without contract locks, so an older instance goes by the version",
      (_, null) => "there are no messages to compare, so an older instance goes by the version",
      _ => null,
    });
  }
}
