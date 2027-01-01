// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Refuses at startup a perspective that applies an event type a converter replaces and nothing the converter makes of it
/// (#2837). A perspective only sees what an event became, so its read model would silently stop changing.
/// </summary>
/// <remarks>Registered with the first converter, and reads only registrations.</remarks>
/// <param name="services">The host's services.</param>
/// <docs>fundamentals/events/event-upcasting</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/ReplacedEventValidatorTests.cs</tests>
public sealed class ReplacedEventValidator(IServiceProvider services) : IHostedService {
  private readonly IServiceProvider _services = services ?? throw new ArgumentNullException(nameof(services));

  /// <inheritdoc />
  public Task StartAsync(CancellationToken cancellationToken) {
    _ = _services.GetService<IPerspectiveRunnerRegistry>();
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
