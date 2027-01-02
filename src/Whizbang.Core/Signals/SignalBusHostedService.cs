// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Signals;

/// <summary>
/// Hosts the <see cref="SignalBus"/>: starts every DI-registered <see cref="ISignalTransport"/>
/// and <see cref="ISignalSource"/> with the host, so wire doorbells reach subscribers without any
/// component calling <see cref="SignalBus.StartAsync"/> by hand. Before this service existed the
/// bus was registered but never started in a real host — every NOTIFY doorbell was silently
/// dropped and all work pumps ran at poll cadence (issue #505).
/// </summary>
/// <remarks>
/// After the bus starts, a background loop verifies the wire route <em>functionally</em>: each
/// transport publishes a loopback <see cref="SignalBusProbeSignal"/> targeted at this instance and
/// must deliver it back through the full route (routing maps → wire → typed dispatch) within
/// <see cref="SignalBusOptions.ProbeTimeoutMilliseconds"/>. A socket-level self-test cannot catch a
/// dead routing layer — the exact false-healthy that hid #505. The probe re-runs every
/// <see cref="SignalBusOptions.ReProbeIntervalMilliseconds"/> so a listener that dies mid-run is
/// caught even when idle. Verdicts land in <see cref="SignalBusLivenessState"/>, which the
/// <c>signal-bus</c> health component reports. After a failed probe the loop retries on the short
/// <see cref="SignalBusOptions.FailedProbeRetryDelaysMilliseconds"/> backoff before returning to the
/// normal interval, so a transient miss clears within seconds while a dead route keeps being reported.
/// The verdict feeds the health component only; it does not change how the work pumps run.
/// </remarks>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusHostingTests.cs:AddWhizbangSignalBus_HostStartAlone_StartsRegisteredTransportsAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeTests.cs:HostedStart_ProbeVerifiesWireRoute_ViaInMemoryAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeTests.cs:HostedStart_DeadTransport_ProbeMarksWireRouteFailedAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeBackoffTests.cs:TransientFirstProbeFailure_ReturnsToOperationalWithinTheBackoffAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeBackoffTests.cs:DeadTransport_StaysDegraded_BacksOffThenReturnsToTheNormalIntervalAsync</tests>
public sealed partial class SignalBusHostedService(
  SignalBus bus,
  SignalBusLivenessState liveness,
  IEnumerable<ISignalTransport> transports,
  ILogger<SignalBusHostedService> logger,
  IServiceInstanceProvider instanceProvider,
  IOptions<SignalBusOptions> options,
  TimeProvider? timeProvider = null
) : IHostedService, IDisposable {
  private readonly SignalBus _bus = ArgumentGuard.NotNull(bus);
  private readonly SignalBusLivenessState _liveness = ArgumentGuard.NotNull(liveness);
  private readonly ISignalTransport[] _transports = [.. ArgumentGuard.NotNull(transports)];
  private readonly ILogger<SignalBusHostedService> _logger = ArgumentGuard.NotNull(logger);
  private readonly SignalBusOptions _options = options?.Value ?? new SignalBusOptions();
  private readonly IServiceInstanceProvider _instanceProvider = instanceProvider;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private int[] _retryDelays = [];

  /// <summary>
  /// Holds a request for a probe before the next one is due (#3495). One waiting request stands for any number, and a
  /// request that arrives while the host stops is simply never read.
  /// </summary>
  private readonly Channel<bool> _probeNow =
    Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

  private readonly CancellationTokenSource _stopCts = new();
  private Task? _probeLoop;

  /// <inheritdoc />
  public async Task StartAsync(CancellationToken cancellationToken) {
    await _bus.StartAsync(cancellationToken).ConfigureAwait(false);
    LogBusStarted(_logger, _transports.Length);
    _liveness.ProbeRequested += _requestProbe;
    _probeLoop = Task.Run(() => _probeLoopAsync(_stopCts.Token), CancellationToken.None);
  }

  /// <inheritdoc />
  public async Task StopAsync(CancellationToken cancellationToken) {
    _liveness.ProbeRequested -= _requestProbe;
    await _stopCts.CancelAsync().ConfigureAwait(false);
    if (_probeLoop is not null) {
      try {
        await _probeLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        // Host stop raced the loop's own cancellation — both mean "stop"; nothing to surface.
      }
    }
  }

  /// <inheritdoc />
  public void Dispose() => _stopCts.Dispose();

  /// <summary>Makes the loop probe now instead of when the next probe is due.</summary>
  private void _requestProbe() => _ = _probeNow.Writer.TryWrite(true);

  private async Task _probeLoopAsync(CancellationToken stopping) {
    _retryDelays = _options.FailedProbeRetryDelaysMilliseconds ?? [.. SignalBusOptions.DefaultFailedProbeRetryDelaysMilliseconds];
    var consecutiveFailures = 0;
    var timeoutMs = _options.FirstProbeTimeoutMilliseconds ?? _options.ProbeTimeoutMilliseconds;
    while (!stopping.IsCancellationRequested) {
      try {
        var failed = await _probeAllTransportsAsync(timeoutMs, stopping).ConfigureAwait(false);
        _liveness.MarkProbeResult(failed is null, _time.GetUtcNow(), failed);
        if (failed is null) {
          if (consecutiveFailures > 0) {
            LogProbeRecovered(_logger, consecutiveFailures);
          }
          LogProbeVerified(_logger, _transports.Length);
          consecutiveFailures = 0;
        } else {
          consecutiveFailures++;
          _logProbeFailure(failed, timeoutMs, consecutiveFailures, _nextDelayMs(consecutiveFailures));
        }
      } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
        return;
      } catch (Exception ex) {
        // A probe that cannot even run is an unverified route, never a silent pass — the exact
        // silent-failure class this service exists to surface. Mark failed and keep the loop alive.
        _liveness.MarkProbeResult(false, _time.GetUtcNow(), failedTransport: TypeNameFormatter.SimpleName(ex.GetType()));
        consecutiveFailures++;
        LogProbeError(_logger, ex);
      }
      timeoutMs = _options.ProbeTimeoutMilliseconds;

      try {
        using var due = new CancellationTokenSource(TimeSpan.FromMilliseconds(_nextDelayMs(consecutiveFailures)), _time);
        using var dueOrStopping = CancellationTokenSource.CreateLinkedTokenSource(due.Token, stopping);
        _ = await _probeNow.Reader.ReadAsync(dueOrStopping.Token).ConfigureAwait(false);
      } catch (OperationCanceledException) when (!stopping.IsCancellationRequested) {
        // The next probe is due and nothing asked for one sooner.
      } catch (OperationCanceledException) {
        return;
      }
    }
  }

  /// <summary>
  /// The wait before the next probe: after the Nth consecutive failure, the Nth retry delay while
  /// the backoff lasts; otherwise (a pass, or the backoff exhausted) the normal re-probe interval.
  /// </summary>
  private int _nextDelayMs(int consecutiveFailures) =>
    consecutiveFailures > 0 && consecutiveFailures <= _retryDelays.Length
      ? _retryDelays[consecutiveFailures - 1]
      : _options.ReProbeIntervalMilliseconds;

  /// <summary>
  /// A failure with retries left may be transient (a busy database on a cold start) and is a
  /// warning; once the backoff is exhausted every further failure is an error.
  /// </summary>
  private void _logProbeFailure(string transport, int timeoutMs, int consecutiveFailures, int nextDelayMs) {
    if (consecutiveFailures <= _retryDelays.Length) {
      LogProbeFailedRetrying(_logger, transport, timeoutMs, nextDelayMs);
    } else {
      LogProbeFailed(_logger, consecutiveFailures, transport, timeoutMs, nextDelayMs);
    }
  }

  /// <summary>
  /// Probe each transport individually — publishing through ONE transport at a time and awaiting
  /// the typed loopback — so the in-memory transport's instant loopback can never vouch for a dead
  /// wire transport. Returns the first failing transport's type name, or null when all delivered.
  /// </summary>
  private async Task<string?> _probeAllTransportsAsync(int timeoutMs, CancellationToken stopping) {
    // With an instance identity, target our own channel — in a fleet, only this instance must ring.
    // Without one (single-process/test hosts) fall back to broadcast, which is still a self-loopback.
    var instanceId = _instanceProvider.InstanceId;
    var target = instanceId == Guid.Empty ? SignalTarget.Broadcast : SignalTarget.Instance(instanceId);
    foreach (var transport in _transports) {
      var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var subscription = _bus.Subscribe<SignalBusProbeSignal>(_ => {
        delivered.TrySetResult();
        return ValueTask.CompletedTask;
      });
      await transport.PublishAsync(new SignalBusProbeSignal(), target, stopping).ConfigureAwait(false);
      try {
        await delivered.Task
          .WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), _time, stopping)
          .ConfigureAwait(false);
      } catch (TimeoutException) {
        return TypeNameFormatter.SimpleName(transport.GetType());
      }
    }
    return null;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Signal bus started: {TransportCount} transport(s) and all pull sources are wired to the host lifecycle")]
  private static partial void LogBusStarted(ILogger logger, int transportCount);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Signal bus wire route verified: all {TransportCount} transport(s) delivered the loopback probe")]
  private static partial void LogProbeVerified(ILogger logger, int transportCount);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Signal bus wire route recovered after {FailedProbes} failed probe(s); the signal-bus health component is Operational again")]
  private static partial void LogProbeRecovered(ILogger logger, int failedProbes);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Signal bus wire-route self-test did not complete: transport {Transport} did not deliver the loopback probe within {TimeoutMs}ms. " +
              "The signal-bus health component reports Degraded until a probe passes or a wire signal arrives; re-probing in {NextProbeMs}ms. " +
              "A single miss is often transient (a busy database during startup)")]
  private static partial void LogProbeFailedRetrying(ILogger logger, string transport, int timeoutMs, int nextProbeMs);

  [LoggerMessage(Level = LogLevel.Error,
    Message = "Signal bus wire route FAILED its self-test {FailedProbes} consecutive time(s): transport {Transport} did not deliver the loopback probe within {TimeoutMs}ms. " +
              "The signal-bus health component reports Degraded until a probe passes or a wire signal arrives. If the route is down, doorbells are not reaching this instance and work is discovered only at the poll interval. " +
              "Check the direct (non-pooled) notify connection string, the shared notify connection's LISTEN subscriptions, and that the transport was started. Next probe in {NextProbeMs}ms")]
  private static partial void LogProbeFailed(ILogger logger, int failedProbes, string transport, int timeoutMs, int nextProbeMs);

  [LoggerMessage(Level = LogLevel.Error,
    Message = "Signal bus wire-route probe threw instead of completing — the route is UNVERIFIED and marked degraded; the probe loop stays alive and will retry")]
  private static partial void LogProbeError(ILogger logger, Exception exception);
}
