// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Transports.AzureServiceBus.OperatingMode;

/// <summary>
/// The environment fence's broker half on Azure Service Bus (#2712): a Whizbang-owned topic per service,
/// <c>whizbang-environment.&lt;service&gt;</c>, whose user metadata names the binding that owns the namespace for this
/// service. One topic per service, because several services (each with its own database and binding) share one
/// namespace. It uses the Manage right auto-provisioning already needs; without an admin client the marker cannot be
/// read, and the broker is not fenced.
/// </summary>
/// <docs>operations/operating-mode/environment-fence#binding-identity</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusOperatingModeTests.cs</tests>
public sealed class AzureServiceBusBindingMarker : IEnvironmentBrokerMarker {
  /// <summary>The prefix of every marker's user metadata.</summary>
  public const string METADATA_PREFIX = "whizbang-binding:";

  private readonly Func<IServiceBusAdminClient?> _admin;

  /// <summary>Creates the marker.</summary>
  /// <param name="admin">Resolves the admin client; null (or a null result) when the namespace cannot be managed.</param>
  /// <param name="brokerNamespace">The namespace's host name.</param>
  /// <param name="serviceName">The service the marker belongs to.</param>
  public AzureServiceBusBindingMarker(Func<IServiceBusAdminClient?> admin, string brokerNamespace, string serviceName) {
    ArgumentNullException.ThrowIfNull(admin);
    ArgumentException.ThrowIfNullOrWhiteSpace(brokerNamespace);
    ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
    _admin = admin;
    // not a transport name: the environment fence's marker, which the shared naming does not cover yet (#3539)
    BrokerNamespace = brokerNamespace.ToLowerInvariant();
    // not a transport name: the environment fence's marker, which the shared naming does not cover yet (#3539)
    TopicName = "whizbang-environment." + new string([.. serviceName.ToLowerInvariant()
      .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')]);
  }

  /// <inheritdoc />
  public string BrokerNamespace { get; }

  /// <summary>The marker topic's name.</summary>
  public string TopicName { get; }

  /// <inheritdoc />
  public async Task<BrokerMarkerCheck> CheckAsync(Guid bindingId, bool claimIfAbsent, CancellationToken cancellationToken) {
    if (_admin() is not { } admin) {
      return BrokerMarkerCheck.Unverifiable;
    }
    try {
      var metadata = await admin.GetTopicUserMetadataAsync(TopicName, cancellationToken).ConfigureAwait(false);
      if (metadata is null) {
        if (!claimIfAbsent) {
          return BrokerMarkerCheck.Absent;
        }
        await admin.WriteTopicUserMetadataAsync(TopicName, METADATA_PREFIX + bindingId, cancellationToken).ConfigureAwait(false);
        // Read it back: another instance may have claimed it in the same moment.
        return _compare(await admin.GetTopicUserMetadataAsync(TopicName, cancellationToken).ConfigureAwait(false), bindingId) switch {
          BrokerMarkerCheck.Matches => BrokerMarkerCheck.Claimed,
          var other => other,
        };
      }
      return _compare(metadata, bindingId);
    } catch (Exception ex) when (ex is NotSupportedException or UnauthorizedAccessException
        || ex is ServiceBusException { Reason: ServiceBusFailureReason.ServiceCommunicationProblem }) {
      return BrokerMarkerCheck.Unverifiable;
    }
  }

  /// <inheritdoc />
  public async Task WriteAsync(Guid bindingId, CancellationToken cancellationToken) {
    var admin = _admin() ?? throw new InvalidOperationException(
      "The broker marker cannot be written without an admin client (enable auto-provisioning, which needs the Manage right).");
    await admin.WriteTopicUserMetadataAsync(TopicName, METADATA_PREFIX + bindingId, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// A marker naming <paramref name="bindingId"/> matches; one naming another binding, or metadata that is not a
  /// marker at all on Whizbang's own marker topic, is foreign (failing closed).
  /// </summary>
  private static BrokerMarkerCheck _compare(string? metadata, Guid bindingId) =>
    metadata?.StartsWith(METADATA_PREFIX, StringComparison.Ordinal) == true
      && Guid.TryParse(metadata.AsSpan(METADATA_PREFIX.Length), out var marked) && marked == bindingId
      ? BrokerMarkerCheck.Matches
      : BrokerMarkerCheck.Foreign;
}
