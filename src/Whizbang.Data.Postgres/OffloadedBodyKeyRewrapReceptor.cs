// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>SCAFFOLD</summary>
public sealed class OffloadedBodyKeyRewrapReceptor(IServiceProvider services, ILogger<OffloadedBodyKeyRewrapReceptor> logger) : IReceptor<RewrapOffloadedBodyKeysCommand> {
  /// <inheritdoc />
  public ValueTask HandleAsync(RewrapOffloadedBodyKeysCommand message, CancellationToken cancellationToken = default) {
    _ = services;
    _ = logger;
    return ValueTask.CompletedTask;
  }
}

internal sealed class OffloadedBodyKeyRewrapReceptorRegistrar(
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    ILogger<OffloadedBodyKeyRewrapReceptor> receptorLogger) : IHostedService {
  public Task StartAsync(CancellationToken cancellationToken) {
    _ = services;
    _ = scopeFactory;
    _ = receptorLogger;
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class OffloadedBodyKeyRewrapRegistration {
  internal static IServiceCollection AddOffloadedBodyKeyRewrap(this IServiceCollection services) => services;
}
