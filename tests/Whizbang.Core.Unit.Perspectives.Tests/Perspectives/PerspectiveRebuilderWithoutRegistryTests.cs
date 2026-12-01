// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The rebuilder on a host that hosts no perspectives (#2718): the perspective registry is generated only for a host
/// with at least one perspective, so on any other host it is absent. A rebuild there names a perspective this host does
/// not run, and is answered as one: a failed result that says no runner was found, and no streams to replay. It never
/// throws for the missing registry.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#a-service-with-no-perspectives</docs>
public class PerspectiveRebuilderWithoutRegistryTests {
  private static PerspectiveRebuilder _rebuilderWithoutRegistry() {
    var sp = new ServiceCollection().BuildServiceProvider();
    return new PerspectiveRebuilder(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);
  }

  [Test]
  public async Task RebuildStreamsAsync_OnAHostWithNoRegistry_ReportsNoRunner_NotAMissingServiceAsync() {
    var rebuilder = _rebuilderWithoutRegistry();

    var result = await rebuilder.RebuildStreamsAsync("Elsewhere.OrderSummary", [Guid.Parse("019a2718-0000-7000-8000-000000000002")]);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.Error!).Contains("No runner found for perspective 'Elsewhere.OrderSummary'")
      .Because("a host with no perspectives runs none of them; that is the answer, not a missing service");
  }

  [Test]
  public async Task ResolveStreamIdsAsync_OnAHostWithNoRegistry_HasNoStreamsToReplayAsync() {
    var rebuilder = _rebuilderWithoutRegistry();

    var streams = await rebuilder.ResolveStreamIdsAsync("Elsewhere.OrderSummary");

    await Assert.That(streams).IsNotNull();
    await Assert.That(streams).IsEmpty()
      .Because("no perspective of that name is hosted here, so it has no streams to replay here");
  }
}
