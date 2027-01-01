// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using RabbitMQ.Client;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>Ends what one test opened on the shared broker, its virtual host last.</summary>
internal static class RabbitMqTestTeardown {
  /// <summary>
  /// Closes the client side, then deletes the virtual host with everything the test declared. Awaited, because a deletion
  /// the process exits on leaves the virtual host behind. The client side failing to close is written down and does not keep
  /// the virtual host, whose deletion closes the connection from the broker.
  /// </summary>
  internal static async Task EndAsync(
      RabbitMqTestVirtualHost? virtualHost, IConnection? connection, RabbitMQChannelPool? pool, RabbitMQTransport? transport = null) {
    try {
      if (transport is not null) {
        await transport.DisposeAsync();
      }
      pool?.Dispose();
      if (connection is not null) {
        await connection.CloseAsync();
        await connection.DisposeAsync();
      }
    } catch (Exception ex) {
      Console.WriteLine($"[RabbitMqTestTeardown] Closing the client side failed: {ex}");
    } finally {
      if (virtualHost is not null) {
        await virtualHost.DisposeAsync();
      }
    }
  }
}
