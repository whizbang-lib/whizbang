// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Workers;

/// <summary>
/// This service's own id, as a consumer worker's receive rules read it (#3246, #3295): read from the store only for an event
/// of a namespace this service owns that arrives under an origin, so the ordinary receive pays nothing, and kept once known,
/// since a service's id never changes. <see cref="Guid.Empty"/> otherwise, which refuses nothing as returned
/// (<see cref="ReturnedOwnEvents.IsReturned"/>). One per worker.
/// </summary>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerEchoTests.cs:ThisServicesId_OnceKnown_IsAskedOnce_AndWhileUnknown_IsAskedAgainAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:ThisServicesId_OnceKnown_IsAskedOnce_ForEveryReturnedEventAsync</tests>
internal sealed class ReceivedOwnEventLocalId {
  // A reference, so a concurrent receive reads the whole id or none of it.
  private System.Runtime.CompilerServices.StrongBox<Guid>? _known;

  /// <summary>This service's id for the rule to judge <paramref name="envelope"/> by, or <see cref="Guid.Empty"/>.</summary>
  /// <param name="envelope">The received envelope.</param>
  /// <param name="envelopeType">The envelope type name the transport carried.</param>
  /// <param name="ownedDomains">This service's owned domains.</param>
  /// <param name="scopedProvider">The receive scope; its <see cref="IWorkCoordinator"/> names the id.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The id, or <see cref="Guid.Empty"/>.</returns>
  public async Task<Guid> ForAsync(IMessageEnvelope envelope, string? envelopeType, IReadOnlyCollection<string> ownedDomains,
      IServiceProvider scopedProvider, CancellationToken cancellationToken) {
    if (!ReturnedOwnEvents.IsOwnType(envelopeType, ownedDomains) || envelope.SourceServiceId == Guid.Empty) {
      return Guid.Empty;
    }
    if (Volatile.Read(ref _known) is { } known) {
      return known.Value;
    }
    if (scopedProvider.GetService<IWorkCoordinator>() is not { } coordinator) {
      return Guid.Empty;
    }
    var id = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    if (id != Guid.Empty) {
      Volatile.Write(ref _known, new System.Runtime.CompilerServices.StrongBox<Guid>(id));
    }
    return id;
  }
}
