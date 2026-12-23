// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// RED stub (#3290): the behavior lands in the GREEN commit.
#pragma warning disable CA1822, S2325, RCS1163, RCS1213, S1144, IDE0060, S1172, CA1823, IDE0052, S4136, CS0067, RCS1175, IDE0051, S3241, CA1801, CS1591, S1186

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.RunRequests;

namespace Whizbang.Data.Postgres.RunRequests;

/// <summary>Records the run request each on-demand command carries (#3290). Not yet implemented.</summary>
public sealed class RunRequestReceptor : IReceptor<RunMaintenanceNowCommand>, IReceptor<RunIntegrityNowCommand>, IReceptor<RunWorkerNowCommand> {
  internal RunRequestReceptor(RunRequestIntake intake) { }

  /// <inheritdoc />
  public ValueTask HandleAsync(RunMaintenanceNowCommand message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

  /// <inheritdoc />
  public ValueTask HandleAsync(RunIntegrityNowCommand message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

  /// <inheritdoc />
  public ValueTask HandleAsync(RunWorkerNowCommand message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

internal sealed class RunRequestReceptorRegistrar(IServiceProvider services) : IHostedService {
  private readonly IServiceProvider _services = services;

  public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class RunRequestRegistration {
  internal static IServiceCollection AddWhizbangPostgresRunRequests(this IServiceCollection services) => services;
}
