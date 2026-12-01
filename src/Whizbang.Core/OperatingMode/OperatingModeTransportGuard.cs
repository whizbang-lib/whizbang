// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// A transport that wraps another (#2712): the operating-mode guard, a namespace router. Code that needs the concrete
/// transport (a health source reading broker metrics) unwraps it with <see cref="TransportDecorators.Innermost"/>.
/// </summary>
/// <docs>operations/operating-mode/framework-behavior#transport-guard</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeTransportGuardTests.cs:Innermost_UnwrapsEveryDecoratorAsync</tests>
public interface ITransportDecorator {
  /// <summary>The transport this one wraps.</summary>
  ITransport Inner { get; }
}

/// <summary>Unwrapping decorated transports.</summary>
/// <docs>operations/operating-mode/framework-behavior#transport-guard</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeTransportGuardTests.cs:Innermost_UnwrapsEveryDecoratorAsync</tests>
public static class TransportDecorators {
  /// <summary>The transport under every <see cref="ITransportDecorator"/>.</summary>
  /// <param name="transport">A transport, decorated or not.</param>
  /// <returns>The innermost transport.</returns>
  public static ITransport Innermost(ITransport transport) {
    ArgumentNullException.ThrowIfNull(transport);
    while (transport is ITransportDecorator decorator) {
      transport = decorator.Inner;
    }
    return transport;
  }
}

/// <summary>
/// A broker operation the operating state does not allow right now (#2712): the capability is held (or suppressed, or
/// denied). Nothing reached the broker. A caller that keeps work (the outbox, a redelivery) keeps it pending and tries
/// again when the capability returns.
/// </summary>
/// <docs>operations/operating-mode/framework-behavior#transport-guard</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeTransportGuardTests.cs</tests>
public sealed class CapabilityHeldException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public CapabilityHeldException() : base("The operating state does not allow this broker operation now.") { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  public CapabilityHeldException(string message) : base(message) { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public CapabilityHeldException(string message, Exception innerException) : base(message, innerException) { }

  /// <summary>The capability that was not allowed.</summary>
  public string? Capability { get; private init; }

  /// <summary>Its outcome at the time.</summary>
  public CapabilityOutcome Outcome { get; private init; }

  /// <summary>The exception for <paramref name="capability"/> in <paramref name="state"/>.</summary>
  /// <param name="capability">The capability.</param>
  /// <param name="state">The state that does not allow it.</param>
  /// <returns>The exception.</returns>
  public static CapabilityHeldException For(string capability, OperatingStateSnapshot state) {
    ArgumentNullException.ThrowIfNull(state);
    var outcome = state.Outcome(capability);
    return new CapabilityHeldException(
      capability + " is " + outcome + " in operating mode " + state.Mode + " (" + state.Reason + "); nothing reached the broker") {
      Capability = capability,
      Outcome = outcome,
    };
  }
}

/// <summary>
/// The operating-mode guard around the registered transport (#2712): every publish, send and batch needs
/// <see cref="OperatingCapabilities.MESSAGING_RELAY"/>, every subscribe and dead-letter subscribe needs
/// <see cref="OperatingCapabilities.MESSAGING_CONSUME"/>. Every transport registration goes through
/// <see cref="TransportRegistration.AddWhizbangTransport"/>, which puts this guard around it, so the paths that publish
/// without the outbox (redelivery, the integrity workers, the dispatcher's bridge, the transport manager) pass it too.
/// </summary>
/// <remarks>
/// A held operation throws <see cref="CapabilityHeldException"/> and reaches nothing. The guard resolves the state
/// first, so a call made before the startup resolution finished waits for it rather than being refused for it.
/// </remarks>
/// <docs>operations/operating-mode/framework-behavior#transport-guard</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeTransportGuardTests.cs</tests>
public sealed class OperatingModeTransportGuard : ITransport, ITransportWithRecovery, ITransportDecorator, IAsyncDisposable {
  private readonly IOperatingState _state;

  /// <summary>Creates the guard.</summary>
  /// <param name="inner">The transport it guards.</param>
  /// <param name="state">The operating state it obeys.</param>
  public OperatingModeTransportGuard(ITransport inner, IOperatingState state) {
    ArgumentNullException.ThrowIfNull(inner);
    ArgumentNullException.ThrowIfNull(state);
    Inner = inner;
    _state = state;
  }

  /// <inheritdoc />
  public ITransport Inner { get; }

  /// <inheritdoc />
  public bool IsInitialized => Inner.IsInitialized;

  /// <inheritdoc />
  public TransportCapabilities Capabilities => Inner.Capabilities;

  /// <inheritdoc />
  public long? MaxMessageSizeBytes => Inner.MaxMessageSizeBytes;

  /// <inheritdoc />
  public Task InitializeAsync(CancellationToken cancellationToken = default) => Inner.InitializeAsync(cancellationToken);

  /// <inheritdoc />
  public ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default) =>
    Inner.CheckConnectivityAsync(cancellationToken);

  /// <inheritdoc />
  public async Task PublishAsync(
      IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
      ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
    await _requireAsync(OperatingCapabilities.MESSAGING_RELAY, cancellationToken).ConfigureAwait(false);
    await Inner.PublishAsync(envelope, destination, envelopeType, preSerializedBytes, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(
      IReadOnlyList<BulkPublishItem> items, TransportDestination destination, CancellationToken cancellationToken = default) {
    await _requireAsync(OperatingCapabilities.MESSAGING_RELAY, cancellationToken).ConfigureAwait(false);
    return await Inner.PublishBatchAsync(items, destination, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
      IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default)
      where TRequest : notnull where TResponse : notnull {
    await _requireAsync(OperatingCapabilities.MESSAGING_RELAY, cancellationToken).ConfigureAwait(false);
    return await Inner.SendAsync<TRequest, TResponse>(requestEnvelope, destination, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination,
      TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
    await _requireAsync(OperatingCapabilities.MESSAGING_CONSUME, cancellationToken).ConfigureAwait(false);
    return await Inner.SubscribeBatchAsync(batchHandler, destination, batchOptions, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<ISubscription> SubscribeToDeadLetterAsync(
      Func<TransportMessage, CancellationToken, Task> handler, TransportDestination destination, CancellationToken cancellationToken = default) {
    await _requireAsync(OperatingCapabilities.MESSAGING_CONSUME, cancellationToken).ConfigureAwait(false);
    return await Inner.SubscribeToDeadLetterAsync(handler, destination, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public void SetRecoveryHandler(Func<CancellationToken, Task>? onRecovered) {
    if (Inner is ITransportWithRecovery recoverable) {
      recoverable.SetRecoveryHandler(onRecovered);
    }
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    if (Inner is IAsyncDisposable asyncDisposable) {
      await asyncDisposable.DisposeAsync().ConfigureAwait(false);
    } else if (Inner is IDisposable disposable) {
      disposable.Dispose();
    }
  }

  /// <summary>
  /// Whether <paramref name="capability"/> is allowed now, resolving the state first: what the outbox asks before it
  /// takes a row, so a held relay leaves rows pending and charges no attempt.
  /// </summary>
  /// <param name="capability">A capability name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it is allowed.</returns>
  public async Task<bool> AllowsAsync(string capability, CancellationToken cancellationToken = default) {
    try {
      await _requireAsync(capability, cancellationToken).ConfigureAwait(false);
      return true;
    } catch (CapabilityHeldException) {
      return false;
    }
  }

  private async Task _requireAsync(string capability, CancellationToken cancellationToken) {
    var state = _state.Current;
    if (state.Can(capability)) {
      return;
    }
    if (!state.IsResolved) {
      try {
        state = await _state.EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        throw new CapabilityHeldException(
          capability + " is held: the operating state is not resolved yet (" + ex.Message + "); nothing reached the broker", ex);
      }
      if (state.Can(capability)) {
        return;
      }
    }
    throw CapabilityHeldException.For(capability, state);
  }
}

/// <summary>
/// The one way a transport is registered (#2712): the registered <see cref="ITransport"/> is always the operating-mode
/// guard around the transport the factory builds, and the operating state is registered with it. A source-guard test
/// fails when any registration under <c>src</c> adds an <see cref="ITransport"/> any other way.
/// </summary>
/// <docs>operations/operating-mode/framework-behavior#transport-guard</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeTransportGuardTests.cs:AddWhizbangTransport_RegistersTheGuardAroundTheFactorysTransportAsync</tests>
public static class TransportRegistration {
  /// <summary>Registers <paramref name="factory"/>'s transport behind the operating-mode guard, as the one <see cref="ITransport"/>.</summary>
  /// <param name="services">The service collection.</param>
  /// <param name="factory">Builds the transport (connects, initializes).</param>
  /// <returns>The same collection.</returns>
  public static IServiceCollection AddWhizbangTransport(this IServiceCollection services, Func<IServiceProvider, ITransport> factory) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(factory);
    services.AddWhizbangOperatingState();
    services.AddSingleton<ITransport>(sp => new OperatingModeTransportGuard(factory(sp), sp.GetRequiredService<IOperatingState>()));
    return services;
  }

  /// <summary>
  /// Refuses to connect to <paramref name="brokerNamespace"/> when it is protected against this environment
  /// (<see cref="OperatingModeDiagnostics.ProtectedNamespaceRefused"/>): it belongs to another environment. Every
  /// transport registration calls it before it creates a client, so no client is created, nothing is provisioned and
  /// nothing is subscribed.
  /// </summary>
  /// <param name="services">The container being resolved.</param>
  /// <param name="brokerNamespace">The namespace about to be connected to (a host name).</param>
  /// <exception cref="ProtectedNamespaceException">It is protected against this environment.</exception>
  public static void EnsureMayConnect(IServiceProvider services, string? brokerNamespace) {
    ArgumentNullException.ThrowIfNull(services);
    var options = services.GetService<IOptionsMonitor<OperatingModeOptions>>()?.CurrentValue;
    if (options?.Fence.IsProtectedAgainst(brokerNamespace, options.EnvironmentId) == true) {
      throw new ProtectedNamespaceException(
        OperatingModeDiagnostics.ProtectedNamespaceRefused + ": '" + brokerNamespace + "' belongs to another environment than '"
        + options.EnvironmentId + "'. Point the service at its own namespace; never remove the entry to make it connect.");
    }
  }
}

/// <summary>The transport did not connect: the namespace is protected for another environment (<see cref="OperatingModeDiagnostics.ProtectedNamespaceRefused"/>).</summary>
/// <docs>operations/operating-mode/environment-fence#protected-namespaces</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeTransportGuardTests.cs:EnsureMayConnect_RefusesANamespaceProtectedForAnotherEnvironmentAsync</tests>
public sealed class ProtectedNamespaceException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public ProtectedNamespaceException() : base(OperatingModeDiagnostics.ProtectedNamespaceRefused.ToString()) { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  public ProtectedNamespaceException(string message) : base(message) { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public ProtectedNamespaceException(string message, Exception innerException) : base(message, innerException) { }
}
