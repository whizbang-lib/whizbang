// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using RabbitMQ.Client;

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// An <see cref="IConnectionFactory"/> whose connect step is supplied per test. Only the
/// no-hostname overload is used by the retry helper; the rest refuse so a wiring mistake
/// surfaces instead of quietly returning nothing.
/// </summary>
internal sealed class ScriptedConnectionFactory(Func<int, Task<IConnection>> connect) : IConnectionFactory {
  private int _attempts;

  public int Attempts => _attempts;

  public Task<IConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) =>
    connect(Interlocked.Increment(ref _attempts));

  public Task<IConnection> CreateConnectionAsync(string clientProvidedName, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException("The retry helper never names the client.");
  public Task<IConnection> CreateConnectionAsync(IEnumerable<string> hostnames, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException("The retry helper never supplies hostnames.");
  public Task<IConnection> CreateConnectionAsync(IEnumerable<string> hostnames, string clientProvidedName, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException("The retry helper never supplies hostnames with a client name.");
  public Task<IConnection> CreateConnectionAsync(IEnumerable<AmqpTcpEndpoint> endpoints, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException("The retry helper never supplies endpoints.");
  public Task<IConnection> CreateConnectionAsync(IEnumerable<AmqpTcpEndpoint> endpoints, string clientProvidedName, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException("The retry helper never supplies endpoints with a client name.");
  public IAuthMechanismFactory AuthMechanismFactory(IEnumerable<string> mechanismNames) =>
    throw new NotSupportedException("The retry helper never negotiates auth mechanisms.");

  public IDictionary<string, object?> ClientProperties { get; set; } = new Dictionary<string, object?>();
  public string Password { get; set; } = "";
  public ushort RequestedChannelMax { get; set; }
  public uint RequestedFrameMax { get; set; }
  public TimeSpan RequestedHeartbeat { get; set; }
  public string UserName { get; set; } = "";
  public string VirtualHost { get; set; } = "/";
  public ICredentialsProvider? CredentialsProvider { get; set; }
  public Uri Uri { get; set; } = new("amqp://probe-host:5672");
  public string? ClientProvidedName { get; set; }
  public TimeSpan HandshakeContinuationTimeout { get; set; }
  public TimeSpan ContinuationTimeout { get; set; }
  public ushort ConsumerDispatchConcurrency { get; set; }
}
