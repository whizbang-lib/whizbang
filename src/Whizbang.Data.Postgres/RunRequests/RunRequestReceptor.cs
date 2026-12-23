// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;

namespace Whizbang.Data.Postgres.RunRequests;

/// <summary>
/// Records the run request each on-demand command carries (#3290): <see cref="RunMaintenanceNowCommand"/>,
/// <see cref="RunIntegrityNowCommand"/> and <see cref="RunWorkerNowCommand"/>. The instance that receives the command
/// records the request; the duty holder runs it on its next tick.
/// </summary>
/// <remarks>
/// A built-in receptor lives in a driver assembly, not in Whizbang.Core, and is registered at runtime by its registrar at
/// the three stages a receptor without <c>[FireAt]</c> uses, so the command is recorded whether it is dispatched locally
/// or received. Recording is idempotent on the request id, so the sender's own copy and every redelivery are one request.
/// </remarks>
/// <docs>operations/infrastructure/run-on-demand#the-commands</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/RunRequests/DapperRunRequestTests.cs</tests>
public sealed class RunRequestReceptor : IReceptor<RunMaintenanceNowCommand>, IReceptor<RunIntegrityNowCommand>, IReceptor<RunWorkerNowCommand> {
  private readonly RunRequestIntake _intake;

  internal RunRequestReceptor(RunRequestIntake intake) {
    ArgumentNullException.ThrowIfNull(intake);
    _intake = intake;
  }

  /// <inheritdoc />
  public async ValueTask HandleAsync(RunMaintenanceNowCommand message, CancellationToken cancellationToken = default) =>
    _ = await _intake.SubmitAsync(message, cancellationToken).ConfigureAwait(false);

  /// <inheritdoc />
  public async ValueTask HandleAsync(RunIntegrityNowCommand message, CancellationToken cancellationToken = default) =>
    _ = await _intake.SubmitAsync(message, cancellationToken).ConfigureAwait(false);

  /// <inheritdoc />
  public async ValueTask HandleAsync(RunWorkerNowCommand message, CancellationToken cancellationToken = default) =>
    _ = await _intake.SubmitAsync(message, cancellationToken).ConfigureAwait(false);
}

/// <summary>
/// Registers <see cref="RunRequestReceptor"/> with the receptor registry at startup (#3290), at the three stages a
/// receptor without <c>[FireAt]</c> uses. In-memory registration only; it touches no database.
/// </summary>
internal sealed class RunRequestReceptorRegistrar(IServiceProvider services) : IHostedService {
  public Task StartAsync(CancellationToken cancellationToken) {
    var registry = services.GetService<IReceptorRegistry>();
    // INullDefault, not null: registering into the turnkey null registry throws by design.
    if (registry is null or INullDefault || services.GetService<RunRequestIntake>() is not { } intake) {
      return Task.CompletedTask;
    }
    var receptor = new RunRequestReceptor(intake);
    LifecycleStage[] stages = [LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline, LifecycleStage.PostInboxInline];
    foreach (var stage in stages) {
      registry.Register<RunMaintenanceNowCommand>(receptor, stage);
      registry.Register<RunIntegrityNowCommand>(receptor, stage);
      registry.Register<RunWorkerNowCommand>(receptor, stage);
    }
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The run requests' registration both Postgres drivers make (#3290): the request store over <c>wh_run_requests</c> and
/// the registrar of the commands' receptor. A host never registers either itself.
/// </summary>
internal static class RunRequestRegistration {
  /// <summary>Registers the run request store and the commands' receptor. Idempotent.</summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  internal static IServiceCollection AddWhizbangPostgresRunRequests(this IServiceCollection services) {
    services.AddWhizbangRunRequests();
    // Scoped, so a store used inside a maintenance-lane scope opens its connections on the lane (#2910).
    services.TryAddScoped<IRunRequestStore>(sp => new PostgresRunRequestStore(PostgresArchiveConnection.For(sp)));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RunRequestReceptorRegistrar>(sp =>
      new RunRequestReceptorRegistrar(sp)));
    return services;
  }
}
