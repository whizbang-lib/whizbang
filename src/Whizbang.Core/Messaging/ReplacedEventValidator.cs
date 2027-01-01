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
    var misses = _misses();
    return misses.Count == 0
      ? Task.CompletedTask
      : throw new InvalidOperationException(
        "These perspectives apply an event type that a registered upcaster replaces, and none of the types it becomes, so they "
        + "would never see those events: " + string.Join("; ", misses) + ". Apply the new type in the perspective. It may go on "
        + "applying the old one as well, for an event the upcaster declines.");
  }

  private List<string> _misses() {
    using var scope = _services.CreateScope();
    var perspectives = scope.ServiceProvider.GetService<IPerspectiveRunnerRegistry>()?.GetRegisteredPerspectives() ?? [];
    var upcasters = scope.ServiceProvider.GetRequiredService<MessageUpcasterPipeline>();
    return [.. perspectives.SelectMany(perspective => _missedBy(perspective, upcasters))];
  }

  private static IEnumerable<string> _missedBy(PerspectiveRegistrationInfo perspective, MessageUpcasterPipeline upcasters) =>
    perspective.EventTypes
      .Select(applied => (Applied: applied, Becomes: upcasters.TypeNamesMadeFrom(applied)))
      .Where(e => e.Becomes.Count > 0 && !e.Becomes.Intersect(perspective.EventTypes, StringComparer.Ordinal).Any())
      .Select(e => $"'{perspective.ClrTypeName}' applies '{e.Applied}', which becomes {string.Join(" or ", e.Becomes.Select(static name => $"'{name}'"))}");

  /// <inheritdoc />
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
