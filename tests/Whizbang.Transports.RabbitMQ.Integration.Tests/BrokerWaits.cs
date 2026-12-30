// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>How long these tests wait for the shared broker before they report that something never happened.</summary>
internal static class BrokerWaits {
  /// <summary>
  /// The limit on one wait for a delivery or a subscription. A wait ends on its signal, so this is reached only when the
  /// signal never comes. It is not a performance bound: a broker on a busy host can stop answering for over ten seconds
  /// and then deliver everything. It stays under each test's own 90-second timeout, so a lost message is reported as one.
  /// </summary>
  internal static TimeSpan Signal => TimeSpan.FromSeconds(60);
}
