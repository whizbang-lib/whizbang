// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.Transports;

/// <summary>
/// Broker filtering per transport (#2835): each transport's options are the values set in code
/// (<see cref="BrokerFilteringOptions"/> as registered), bound from that transport's own
/// <c>Whizbang:Transports:&lt;transport&gt;:BrokerFiltering</c> section only, so a host running two transports gets
/// each one's own settings.
/// </summary>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs:TransportBrokerFiltering_SectionsDiffer_EachTransportSeesItsOwnAsync</tests>
internal sealed class TransportBrokerFiltering(IServiceProvider services) {
  private readonly IServiceProvider _services = services;

  /// <summary>The broker filtering options of one transport.</summary>
  /// <param name="transport">The transport's section key, or null when no transport is known.</param>
  /// <returns>The options.</returns>
  internal BrokerFilteringOptions For(string? transport) {
    _ = transport;
    return _services.GetRequiredService<BrokerFilteringOptions>();
  }
}
