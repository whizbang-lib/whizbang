// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Refuses at startup a host where a perspective that never shows a stale order has a collective event applied to its
/// model (#2788). A collective is written by predicate over many rows, outside any stream's cursor, so it cannot keep that
/// guarantee. The build refuses a perspective that declares it (WHIZ301); a guarantee the service sets for every
/// perspective (<see cref="PerspectiveWorkerOptions.OrderGuarantee"/>) is known only here. The message names each
/// perspective and the collective event applied to its model.
/// </summary>
/// <remarks>
/// Registered by every assembly's collective handler registration
/// (<see cref="CollectiveApplyRegistryServiceCollectionExtensions.AddCollectiveApplyRegistryContribution{TRegistry}"/>),
/// so a host with a collective handler is checked whatever else it registers. It reads only registrations: each
/// perspective's model and declared guarantee as its generated runner registered them
/// (<see cref="PerspectiveOrderGuarantees"/>), and the collective handlers the container serves.
/// </remarks>
/// <param name="services">The host's services.</param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/StrictPerspectiveCollectiveValidatorTests.cs</tests>
public sealed class StrictPerspectiveCollectiveValidator(IServiceProvider services) : IHostedService {
  private readonly IServiceProvider _services = services ?? throw new ArgumentNullException(nameof(services));

  /// <inheritdoc />
  public Task StartAsync(CancellationToken cancellationToken) {
    var serviceGuarantee = (_services.GetService<IOptions<PerspectiveWorkerOptions>>()?.Value ?? new PerspectiveWorkerOptions()).OrderGuarantee;
    var refused = _services.GetCollectiveApplyEntries()
      .SelectMany(entry => PerspectiveOrderGuarantees.StrictPerspectivesOf(entry.ModelType, serviceGuarantee)
        .Select(perspective => $"{perspective} (the collective {TypeNameFormatter.ForLog(entry.EventType)} is applied to its model "
          + $"{TypeNameFormatter.ForLog(entry.ModelType)})"))
      .Distinct(StringComparer.Ordinal)
      .ToList();
    if (refused.Count > 0) {
      throw new InvalidOperationException(
        "These perspectives never show a stale order (NeverShowsStaleOrder), but a collective event is applied to their model: "
        + string.Join("; ", refused) + ". A collective is written by predicate over many rows, outside any stream's cursor, "
        + "so it cannot keep that guarantee. Set Whizbang:Workers:Perspective:OrderGuarantee to RepairsAfter, or declare "
        + "[PerspectiveOrderGuarantee(PerspectiveOrderGuarantee.RepairsAfter)] on each of these perspectives.");
    }
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
