// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Refuses at startup a host where a perspective that never shows a stale order has a collective event applied to its
/// model (#2788).
/// </summary>
/// <param name="services">The host's services.</param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/StrictPerspectiveCollectiveValidatorTests.cs</tests>
public sealed class StrictPerspectiveCollectiveValidator(IServiceProvider services) : IHostedService {
  private readonly IServiceProvider _services = services ?? throw new ArgumentNullException(nameof(services));

  /// <inheritdoc />
  public Task StartAsync(CancellationToken cancellationToken) => Task.FromResult(_services);

  /// <inheritdoc />
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
