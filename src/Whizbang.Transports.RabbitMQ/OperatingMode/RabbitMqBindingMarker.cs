// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Transports.RabbitMQ.OperatingMode;

/// <summary>
/// The environment fence's broker half on RabbitMQ (#2712): a Whizbang-owned durable queue per service,
/// <c>whizbang.environment.&lt;service&gt;</c>, holding one persistent message whose body is the binding id. AMQP cannot
/// read an entity's arguments back (and the broker does not compare an exchange's custom arguments on a redeclare), so
/// the marker is read as a message: fetched without acknowledgement and returned to the queue at once.
/// </summary>
/// <docs>operations/operating-mode/environment-fence#binding-identity</docs>
/// <tests>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/RabbitMqBindingMarkerIntegrationTests.cs</tests>
public sealed class RabbitMqBindingMarker : IEnvironmentBrokerMarker {
  private readonly Func<IConnection> _connection;

  /// <summary>Creates the marker.</summary>
  /// <param name="connection">Resolves the broker connection.</param>
  /// <param name="brokerNamespace">The broker's host (and virtual host) name.</param>
  /// <param name="serviceName">The service the marker belongs to.</param>
  public RabbitMqBindingMarker(Func<IConnection> connection, string brokerNamespace, string serviceName) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(brokerNamespace);
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    _connection = connection;
    // not a transport name: the environment fence's marker, which the shared naming does not cover yet (#3539)
    BrokerNamespace = brokerNamespace.ToLowerInvariant();
    // not a transport name: the environment fence's marker, which the shared naming does not cover yet (#3539)
    QueueName = "whizbang.environment." + serviceName.ToLowerInvariant();
  }

  /// <inheritdoc />
  public string BrokerNamespace { get; }

  /// <summary>The marker queue's name.</summary>
  public string QueueName { get; }

  /// <inheritdoc />
  public async Task<BrokerMarkerCheck> CheckAsync(Guid bindingId, bool claimIfAbsent, CancellationToken cancellationToken) {
    if (await _readAsync(cancellationToken).ConfigureAwait(false) is not { } marked) {
      if (!claimIfAbsent) {
        return BrokerMarkerCheck.Absent;
      }
      await _writeAsync(bindingId, purge: false, cancellationToken).ConfigureAwait(false);
      // Read it back: another instance may have claimed it in the same moment, and the first marker is the one that counts.
      return await _readAsync(cancellationToken).ConfigureAwait(false) == bindingId ? BrokerMarkerCheck.Claimed : BrokerMarkerCheck.Foreign;
    }
    return marked == bindingId ? BrokerMarkerCheck.Matches : BrokerMarkerCheck.Foreign;
  }

  /// <inheritdoc />
  public Task WriteAsync(Guid bindingId, CancellationToken cancellationToken) => _writeAsync(bindingId, purge: true, cancellationToken);

  /// <summary>The binding id the marker names; null when there is no marker (no queue, or an empty one).</summary>
  private async Task<Guid?> _readAsync(CancellationToken cancellationToken) {
    await using var channel = await _connection().CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    try {
      _ = await channel.QueueDeclarePassiveAsync(QueueName, cancellationToken).ConfigureAwait(false);
    } catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == Constants.NotFound) {
      return null;
    }
    var message = await channel.BasicGetAsync(QueueName, autoAck: false, cancellationToken).ConfigureAwait(false);
    if (message is null) {
      return null;
    }
    await channel.BasicNackAsync(message.DeliveryTag, multiple: false, requeue: true, cancellationToken).ConfigureAwait(false);
    // A body that is not a binding id, on Whizbang's own marker queue, is not this binding's: it reads as foreign.
    return Guid.TryParse(System.Text.Encoding.UTF8.GetString(message.Body.Span), out var marked) ? marked : Guid.Empty;
  }

  private async Task _writeAsync(Guid bindingId, bool purge, CancellationToken cancellationToken) {
    await using var channel = await _connection().CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    _ = await channel.QueueDeclareAsync(QueueName, durable: true, exclusive: false, autoDelete: false,
      cancellationToken: cancellationToken).ConfigureAwait(false);
    if (purge) {
      _ = await channel.QueuePurgeAsync(QueueName, cancellationToken).ConfigureAwait(false);
    }
    await channel.BasicPublishAsync(string.Empty, QueueName, mandatory: false,
      new BasicProperties { Persistent = true }, System.Text.Encoding.UTF8.GetBytes(bindingId.ToString()),
      cancellationToken).ConfigureAwait(false);
  }
}
