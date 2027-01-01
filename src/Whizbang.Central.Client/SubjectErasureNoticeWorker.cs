// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Central.Client;

/// <summary>
/// Receives the erasure notifications the central service publishes (#3066) and hands each one's sequence to this
/// service's <see cref="SubjectErasureFollower"/> (<see cref="SubjectErasureFollower.SequenceSeen"/>), which pulls the feed
/// from its cursor at once instead of at its next poll. A notification never erases anything itself: a repeated one, an
/// older one, or one at or below what the follower already knows wakes nothing, and one above the feed's real head makes
/// the follower read the feed and stop where the feed does.
/// </summary>
/// <remarks>
/// One subscription per service (<see cref="SubjectErasureTopic.SubscribeDestination"/>), like the operating-mode control
/// topic: the instance that receives a notification pulls and cascades, and rings its service's other instances over the
/// signal bus as every cascade does. It obeys the instance's run permit: a paused, standing-down or stopping instance
/// receives nothing (#2045). With no transport registered, nothing subscribes and the follower polls, as before;
/// a subscription the broker refuses (one that belongs to another environment) is logged and the follower polls.
/// </remarks>
internal sealed partial class SubjectErasureNoticeWorker : BackgroundService {
  private static readonly TransportBatchOptions _batch = new() { BatchSize = 10, SlideMs = 20, MaxWaitMs = 200 };

  private readonly Func<ITransport?> _transport;
  private readonly SubjectErasureFollower _follower;
  private readonly string _service;
  private readonly SubjectDataProtectionMetrics _metrics;
  private readonly ILogger _logger;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private readonly IDisposable _obedience;
  private volatile ISubscription? _subscription;

  internal SubjectErasureNoticeWorker(Func<ITransport?> transport, SubjectErasureFollower follower, string service,
      SubjectDataProtectionMetrics metrics, Core.RunControl.WhizbangRunPermit runPermit, ILogger<SubjectErasureNoticeWorker> logger) {
    RunPermit = runPermit;
    _transport = transport;
    _follower = follower;
    _service = service;
    _metrics = metrics;
    _logger = logger;
    // #2045: a paused, standing-down or stopping instance receives nothing; its follower still polls when it resumes.
    _obedience = RunPermit.Obey((_, ct) => ApplyAsync(ct));
  }

  /// <summary>The instance's run permit, which pauses the subscription while it is closed (#2045).</summary>
  internal Core.RunControl.WhizbangRunPermit RunPermit { get; }

  private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>Completes once the subscription is open: the signal a test waits on.</summary>
  internal Task WhenSubscribed => _subscribed.Task;

  /// <summary>Whether the subscription is open and receiving.</summary>
  internal bool IsReceiving => _subscription is { IsActive: true };

  /// <summary>Raised after each notification is handled, with whether it woke the follower.</summary>
  internal event Action<SubjectErasureNotice, bool>? Received;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (_transport() is not { } transport) {
      LogNoTransport(_logger, _service);
      return;
    }
    try {
      // Not under the gate (#2988): a subscribe waits while the datastore is unreachable, and a change of the run permit
      // (a stop included) waits for the gate.
      _subscription = await transport.SubscribeBatchAsync(
        HandleAsync, SubjectErasureTopic.SubscribeDestination(_service), _batch, stoppingToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogNotSubscribed(_logger, ex, _service);
      return;
    }
    // The permit may have closed while it subscribed: the subscription receives only while it is open.
    await ApplyAsync(stoppingToken).ConfigureAwait(false);
    LogSubscribed(_logger, _service);
    _subscribed.TrySetResult();
  }

  /// <summary>Hands each notification's sequence to the follower; anything else on the topic is logged and dropped.</summary>
  /// <param name="batch">The messages.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A completed task.</returns>
  internal Task HandleAsync(IReadOnlyList<TransportMessage> batch, CancellationToken cancellationToken) {
    foreach (var message in batch) {
      if (SubjectErasureTopic.Read(message) is not { } notice) {
        LogIgnored(_logger, message.EnvelopeType ?? TypeNameFormatter.ForLog(message.Envelope.Payload.GetType()));
        continue;
      }
      _metrics.CountNoticeReceived();
      // Woken first, on its own line: an argument of a null-conditional call is never evaluated when nothing listens.
      var woke = _follower.SequenceSeen(notice.Sequence);
      Received?.Invoke(notice, woke);
    }
    return Task.CompletedTask;
  }

  /// <summary>Pauses the subscription while the run permit is closed, and resumes it once it reopens.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes once the subscription matches the permit.</returns>
  internal async Task ApplyAsync(CancellationToken cancellationToken) {
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      if (_subscription is not { } subscription) {
        return;
      }
      if (RunPermit.IsRunning) {
        await subscription.ResumeAsync().ConfigureAwait(false);
      } else {
        await subscription.PauseAsync().ConfigureAwait(false);
      }
    } finally {
      _gate.Release();
    }
  }

  /// <inheritdoc />
  public override void Dispose() {
    _obedience.Dispose();
    _subscription?.Dispose();
    _gate.Dispose();
    base.Dispose();
  }

  /// <summary>
  /// Registers the worker (#3066) for a service that follows the central service, or holds its role: it subscribes when a
  /// transport is registered, whenever that registration happens, and does nothing otherwise.
  /// </summary>
  internal static void Register(IServiceCollection services) {
    // Logging is the framework's, TryAdd-based: a host's own logging is untouched, and the worker always has a logger.
    services.AddLogging();
    services.TryAddSingleton(static sp => new SubjectErasureNoticeWorker(
      sp.GetService<ITransport>,
      sp.GetRequiredService<SubjectErasureFollower>(),
      sp.GetService<IServiceInstanceProvider>()?.ServiceName ?? "unnamed",
      sp.GetRequiredService<SubjectDataProtectionMetrics>(),
      // #2045: the instance's one run permit, when the host runs the worker pipeline (which registers it).
      sp.GetService<Core.RunControl.WhizbangRunPermit>() ?? new Core.RunControl.WhizbangRunPermit(),
      sp.GetRequiredService<ILogger<SubjectErasureNoticeWorker>>()));
    Core.Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorker(
      services, Core.Startup.StartupStage.Coordinate, static sp => sp.GetRequiredService<SubjectErasureNoticeWorker>());
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
    Message = "Erasure notifications: service {Service} has no transport; its erasure follower polls the feed")]
  static partial void LogNoTransport(ILogger logger, string service);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Erasure notifications: service {Service} could not subscribe to the erasure topic; its erasure follower polls the feed")]
  static partial void LogNotSubscribed(ILogger logger, Exception exception, string service);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Erasure notifications: service {Service} subscribed to the erasure topic")]
  static partial void LogSubscribed(ILogger logger, string service);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Erasure notifications: a message of type {Type} on the erasure topic is not a readable notification; it is dropped")]
  static partial void LogIgnored(ILogger logger, string type);
}
