// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Transports;

/// <summary>
/// Broker filtering per transport (#2835): each transport's options are a copy of the values set in code
/// (<see cref="BrokerFilteringOptions"/> as registered), bound from that transport's own
/// <c>Whizbang:Transports:&lt;transport&gt;:BrokerFiltering</c> section only, so a host running two transports gets
/// each one's own settings rather than whichever section was bound last.
/// </summary>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs:TransportBrokerFiltering_SectionsDiffer_EachTransportSeesItsOwnAsync</tests>
internal sealed class TransportBrokerFiltering {
  private readonly BrokerFilteringOptions _code;
  private readonly IConfiguration _configuration;
  private readonly ConcurrentDictionary<string, BrokerFilteringOptions> _byTransport = new(StringComparer.Ordinal);

  /// <summary>Binds every transport the host registered, so their sections are read once, at startup.</summary>
  /// <param name="services">The service provider: the code values, the configuration and the registered transports.</param>
  public TransportBrokerFiltering(IServiceProvider services) {
    // Both registrations that construct this (the transport consumer, the subscription builder) TryAdd the code values.
    _code = services.GetRequiredService<BrokerFilteringOptions>();
    // The transport consumer's registration applies TryAddWhizbangDefaults, which guarantees an IConfiguration.
    _configuration = services.GetRequiredService<IConfiguration>();
    foreach (var transport in services.GetServices<TransportConfigurationSection>().Select(section => section.Name)) {
      _byTransport[transport] = _bind(transport);
    }
  }

  /// <summary>The broker filtering options of one transport.</summary>
  /// <param name="transport">The transport's section key, or null when no transport is known: the code values.</param>
  /// <returns>The options.</returns>
  internal BrokerFilteringOptions For(string? transport) =>
    transport is null ? _copy() : _byTransport.GetOrAdd(transport, _bind);

  private BrokerFilteringOptions _bind(string transport) =>
    TransportConsumerOptionsBinder.BindFor(_configuration, transport, _copy());

  private BrokerFilteringOptions _copy() => new() {
    Mode = _code.Mode,
    FailStartupWhenExclusionCannotApply = _code.FailStartupWhenExclusionCannotApply,
  };
}
