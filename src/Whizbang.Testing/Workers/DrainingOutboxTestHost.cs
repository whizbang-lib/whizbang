// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Testing.MultiService;

namespace Whizbang.Testing.Workers;

/// <summary>
/// What a hosted test needs for its host's outbox to drain (#3018). A host built with <c>AddWhizbang</c> and a storage
/// driver alone has no publish strategy (only a transport package registers one), so its outbox drain worker sends
/// nothing and logs "no IMessagePublishStrategy registered": it delivers a schedule occurrence that has no destination
/// (#3408) and leaves every other row, so a test of anything sent through the outbox waits forever. This registers what a
/// transport package registers, over the in-memory wire: the transport, a readiness check that is always ready, and the
/// publish strategy. Call it before <c>AddWhizbang</c>, whose defaults then keep these.
/// </summary>
/// <remarks>Internal test infrastructure of this repository, not part of the published testing API.</remarks>
/// <docs>operations/testing/multi-service-harness</docs>
internal static class DrainingOutboxTestHost {
  /// <summary>Registers the in-memory wire transport and a publish strategy over it, so the host's outbox drains.</summary>
  /// <param name="services">The host's service collection.</param>
  /// <returns>The transport, for a test that reads what was sent.</returns>
  internal static InMemoryWireTransport AddDrainingInMemoryOutbox(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    var transport = new InMemoryWireTransport(JsonContextRegistry.CreateCombinedOptions());
    // Through the guarded registration, as a transport package registers its transport.
    Whizbang.Core.OperatingMode.TransportRegistration.AddWhizbangTransport(services, _ => transport);
    services.AddSingleton<ITransportReadinessCheck>(new DefaultTransportReadinessCheck());
    services.AddSingleton<IMessagePublishStrategy>(sp => new TransportPublishStrategy(
      sp.GetRequiredService<ITransport>(), sp.GetRequiredService<ITransportReadinessCheck>(), sp.GetRequiredService<ILoggerFactory>()));
    return transport;
  }
}
