// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Contracts;

/// <summary>
/// The name of every topic, subscription, queue and exchange the library uses (#3539), each from one function. The
/// transports, the provisioners and the routing strategies call these, and so does a tool that must compute a name
/// itself, so none of them can disagree about what an entity is called. Every function takes names, never a
/// <see cref="Type"/> or a broker type, and is pure. This is naming version 1
/// (<see cref="ContractSemantics.NAMING_VERSION"/>).
/// </summary>
/// <remarks>
/// For a RUNNING service a reader takes the resolved names from the service's own description, which is right for
/// that service whatever its version. These functions are for the library's own call sites and for a reader that has
/// only the inputs.
/// </remarks>
/// <docs>fundamentals/contracts/transport-names</docs>
/// <tests>tests/Whizbang.Contracts.Tests/TransportNamesTests.cs</tests>
public static class TransportNames {
  /// <summary>The topic that carries the commands of every namespace that has no inbox of its own.</summary>
  /// <docs>fundamentals/contracts/transport-names#command-topics</docs>
  public const string SHARED_INBOX_TOPIC = "inbox";

  /// <summary>The prefix of a per-namespace command inbox topic (<c>inbox.</c>).</summary>
  /// <docs>fundamentals/contracts/transport-names#command-topics</docs>
  public const string COMMAND_INBOX_TOPIC_PREFIX = SHARED_INBOX_TOPIC + ".";

  /// <summary>The system broadcast topic every service subscribes to (<c>inbox.whizbang</c>).</summary>
  /// <docs>fundamentals/contracts/transport-names#control-and-broadcast-topics</docs>
  public const string SYSTEM_BROADCAST_TOPIC = COMMAND_INBOX_TOPIC_PREFIX + "whizbang";

  /// <summary>The topic of the control signals that a later one supersedes (<c>inbox.whizbang.control</c>).</summary>
  /// <docs>fundamentals/contracts/transport-names#control-and-broadcast-topics</docs>
  public const string CONTROL_BROADCAST_TOPIC = SYSTEM_BROADCAST_TOPIC + ".control";

  /// <summary>The prefix of each service's own control inbox (<c>inbox.whizbang.service.</c>).</summary>
  /// <docs>fundamentals/contracts/transport-names#control-and-broadcast-topics</docs>
  public const string SERVICE_CONTROL_TOPIC_PREFIX = SYSTEM_BROADCAST_TOPIC + ".service.";

  /// <summary>The topic the operating-mode control plane travels on (<c>whizbang.operating-mode</c>).</summary>
  /// <docs>fundamentals/contracts/transport-names#control-and-broadcast-topics</docs>
  public const string OPERATING_MODE_TOPIC = "whizbang.operating-mode";

  /// <summary>The longest subscription name Azure Service Bus accepts, in characters.</summary>
  /// <docs>fundamentals/contracts/transport-names#azure-service-bus-subscriptions</docs>
  public const int AZURE_SERVICE_BUS_SUBSCRIPTION_MAX_LENGTH = 50;

  /// <summary>
  /// The broker entity of a publish address or a subscribed topic: the address in lower case. A topic, an exchange
  /// and the entity a provisioner creates for them are all named by it.
  /// </summary>
  /// <param name="address">The address or topic.</param>
  /// <returns>The entity name.</returns>
  /// <docs>fundamentals/contracts/transport-names#event-topics</docs>
  public static string TopicEntity(string address) {
    ArgumentNullException.ThrowIfNull(address);
    return address.ToLowerInvariant();
  }

  /// <summary>The topic the events of a contract namespace are published on: the namespace in lower case.</summary>
  /// <param name="contractNamespace">The namespace of the event's contract type.</param>
  /// <returns>The topic (<c>myapp.orders.events</c>).</returns>
  /// <exception cref="ArgumentException">The namespace is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#event-topics</docs>
  public static string EventTopic(string contractNamespace) {
    ArgumentException.ThrowIfNullOrWhiteSpace(contractNamespace);
    return TopicEntity(contractNamespace);
  }

  /// <summary>
  /// The command inbox topic of a contract namespace: <c>inbox.</c> and the namespace in lower case.
  /// </summary>
  /// <param name="contractNamespace">The namespace of the command's contract type.</param>
  /// <returns>The topic (<c>inbox.myapp.orders.commands</c>).</returns>
  /// <exception cref="ArgumentException">The namespace is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#command-topics</docs>
  public static string CommandInboxTopic(string contractNamespace) {
    ArgumentException.ThrowIfNullOrWhiteSpace(contractNamespace);
    return COMMAND_INBOX_TOPIC_PREFIX + TopicEntity(contractNamespace);
  }

  /// <summary>
  /// A service's name in the one form every broker-facing use of it takes: trimmed, lower case, with every character
  /// other than a letter, a digit, <c>.</c>, <c>-</c> and <c>_</c> replaced by <c>-</c>.
  /// </summary>
  /// <param name="serviceName">The service's name.</param>
  /// <returns>The normalized name.</returns>
  /// <exception cref="ArgumentException">The name is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#control-and-broadcast-topics</docs>
  public static string NormalizeServiceName(string serviceName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    var lowered = serviceName.Trim().ToLowerInvariant();
    var chars = new char[lowered.Length];
    for (var i = 0; i < lowered.Length; i++) {
      var c = lowered[i];
      chars[i] = char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-';
    }
    return new string(chars);
  }

  /// <summary>
  /// A service's own control inbox topic: <see cref="SERVICE_CONTROL_TOPIC_PREFIX"/> and the service's normalized name
  /// (<see cref="NormalizeServiceName"/>).
  /// </summary>
  /// <param name="serviceName">The service's name.</param>
  /// <returns>The topic (<c>inbox.whizbang.service.orders</c>).</returns>
  /// <exception cref="ArgumentException">The name is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#control-and-broadcast-topics</docs>
  public static string ServiceControlTopic(string serviceName) =>
    SERVICE_CONTROL_TOPIC_PREFIX + NormalizeServiceName(serviceName);

  /// <summary>
  /// The Azure Service Bus subscription a subscriber reads a topic through: <c>{subscriber}-{topic}</c> in lower case,
  /// with <c># * / \ ,</c> replaced by hyphens, runs of hyphens collapsed and outer hyphens removed, then cut to
  /// <see cref="AZURE_SERVICE_BUS_SUBSCRIPTION_MAX_LENGTH"/> characters. The rule is not one to one: two subscribers
  /// whose names agree after it give one name, which the Azure Service Bus provisioner reports as a finding.
  /// </summary>
  /// <param name="subscriberName">The subscribing service.</param>
  /// <param name="topicName">The topic.</param>
  /// <returns>The subscription name.</returns>
  /// <exception cref="ArgumentException">A name is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#azure-service-bus-subscriptions</docs>
  public static string AzureServiceBusSubscription(string subscriberName, string topicName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(subscriberName);
    ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
    var name = $"{subscriberName}-{topicName}".ToLowerInvariant()
      .Replace('#', '-').Replace('*', '-').Replace('/', '-').Replace('\\', '-').Replace(',', '-');
    while (name.Contains("--", StringComparison.Ordinal)) {
      name = name.Replace("--", "-", StringComparison.Ordinal);
    }
    name = name.Trim('-');
    return name.Length > AZURE_SERVICE_BUS_SUBSCRIPTION_MAX_LENGTH
      ? name[..AZURE_SERVICE_BUS_SUBSCRIPTION_MAX_LENGTH].TrimEnd('-')
      : name;
  }

  /// <summary>
  /// The RabbitMQ queue a subscriber consumes an exchange through: the configured default queue name when one is set,
  /// <c>{subscriber}-{exchange}</c> otherwise. The transport and the provisioner both call this, so the queue that is
  /// declared is the queue that is consumed in every configuration.
  /// </summary>
  /// <param name="defaultQueueName">The configured default queue name, or null when none is set.</param>
  /// <param name="subscriberName">The subscribing service; needed when no default queue name is set.</param>
  /// <param name="exchangeName">The exchange.</param>
  /// <returns>The queue name.</returns>
  /// <exception cref="ArgumentException">
  /// The exchange is null or white space, or no default queue name is set and the subscriber is null or white space.
  /// </exception>
  /// <docs>fundamentals/contracts/transport-names#rabbitmq-queues-and-exchanges</docs>
  public static string RabbitMqQueue(string? defaultQueueName, string? subscriberName, string exchangeName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(exchangeName);
    if (defaultQueueName is not null) {
      return defaultQueueName;
    }
    ArgumentException.ThrowIfNullOrWhiteSpace(subscriberName);
    return $"{subscriberName}-{exchangeName}";
  }

  /// <summary>The dead-letter queue beside a RabbitMQ queue: the queue's name and <c>.dlq</c>.</summary>
  /// <param name="queueName">The queue.</param>
  /// <returns>The dead-letter queue name.</returns>
  /// <exception cref="ArgumentException">The queue name is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#rabbitmq-queues-and-exchanges</docs>
  public static string RabbitMqDeadLetterQueue(string queueName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(queueName);
    return queueName + ".dlq";
  }

  /// <summary>The dead-letter exchange beside a RabbitMQ exchange: the exchange's name and <c>.dlx.direct</c>.</summary>
  /// <param name="exchangeName">The exchange.</param>
  /// <returns>The dead-letter exchange name.</returns>
  /// <exception cref="ArgumentException">The exchange name is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#rabbitmq-queues-and-exchanges</docs>
  public static string RabbitMqDeadLetterExchange(string exchangeName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(exchangeName);
    return exchangeName + ".dlx.direct";
  }

  /// <summary>
  /// The fanout dead-letter exchange earlier releases declared beside a RabbitMQ exchange: the exchange's name and
  /// <c>.dlx</c>. Nothing is published to it any more; the name is kept so a provisioner can unbind from it.
  /// </summary>
  /// <param name="exchangeName">The exchange.</param>
  /// <returns>The earlier dead-letter exchange name.</returns>
  /// <exception cref="ArgumentException">The exchange name is null or white space.</exception>
  /// <docs>fundamentals/contracts/transport-names#rabbitmq-queues-and-exchanges</docs>
  public static string RabbitMqEarlierFanoutDeadLetterExchange(string exchangeName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(exchangeName);
    return exchangeName + ".dlx";
  }
}
