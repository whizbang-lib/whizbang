// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The one rule for which streams a perspective's rebuild refuses: those that are state-based (ephemeral or compacted),
/// whose log is not a rebuildable source of truth. The rebuilder refuses them, and the integrity audit asks the same rule
/// before it spends its auto-rebuild budget on a coverage gap (#2720), so the audit never asks for a rebuild the
/// rebuilder will refuse.
/// </summary>
/// <remarks>
/// A stream an allowed pair mixed (#2255) is not refused for a read model that applies only the pair's Sourced type: the
/// pair's ephemeral type, under every stored name, is passed over for it (<see cref="MixedStreamAllowance.IgnoredByRebuild"/>).
/// With no work coordinator registered nothing is refused, so engines without the flags are unaffected.
/// </remarks>
/// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderTests.cs:RebuildStreamsAsync_AnAllowedMixedStream_RebuildsForADurableOnlyReadModel_AndStaysRefusedForTheOptedInOneAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerGapEligibilityTests.cs</tests>
internal static class PerspectiveRebuildRefusals {
  private static readonly IReadOnlySet<Guid> _none = new HashSet<Guid>();

  /// <summary>The streams among <paramref name="streamIds"/> a rebuild of <paramref name="perspectiveName"/> refuses as
  /// state-based.</summary>
  /// <param name="services">The scope's services: the work coordinator and the message type catalog.</param>
  /// <param name="registry">The perspective registry, or null when none is registered (no mixed-stream allowance applies).</param>
  /// <param name="perspectiveName">The perspective, as the runner names it.</param>
  /// <param name="streamIds">The streams to judge.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The refused streams.</returns>
  internal static async Task<IReadOnlySet<Guid>> StateBasedAmongAsync(
      IServiceProvider services, IPerspectiveRunnerRegistry? registry, string perspectiveName,
      IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken) {
    var coordinator = services.GetService<IWorkCoordinator>();
    if (coordinator is null || streamIds.Count == 0) {
      return _none;
    }
    var catalog = services.GetService<IMessageTypeCatalog>();
    var perspective = registry?.GetRegisteredPerspectives().FirstOrDefault(p => p.ClrTypeName == perspectiveName);
    List<string> ignored = [.. MixedStreamAllowance.IgnoredByRebuild(perspective, MixedStreamAllowance.Allowed(registry))
      .SelectMany(e => MixedStreamAllowance.StoredNames(e, catalog))];
    var stateBased = ignored.Count == 0
      ? await coordinator.GetStateBasedStreamIdsAsync(streamIds, cancellationToken).ConfigureAwait(false)
      : await coordinator.GetStateBasedStreamIdsAsync(streamIds, ignored, cancellationToken).ConfigureAwait(false);
    return new HashSet<Guid>(stateBased);
  }
}
