// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Temporal;
using Whizbang.Core.Versioning;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Keeps one schedule per polled storage change source (#3241): at start it registers the schedule of each source this
/// instance polls (<see cref="StorageChangePoller.Sources"/>), which every instance does and which changes nothing when it is
/// registered already, and cancels the schedules of sources no longer configured.
/// </summary>
/// <remarks>
/// <para>
/// A leftover schedule is found by the pinned id of <see cref="StorageChangePollDue"/> and canceled only while every
/// instance that serves runs one version, library and application both. During a rolling deployment an instance of the
/// earlier version would otherwise cancel the schedule of a source the newer one has just added. While versions are mixed
/// the leftover is left alone, which is harmless (its ticks do nothing), and this instance looks again every
/// <see cref="StorageChangeOptions.PollInterval"/> until it is gone.
/// </para>
/// <para>
/// A registration or a check that fails (the database cannot be reached) is logged and tried again after the same
/// interval. Without the temporal engine there is nothing to do; a service that needs it refused to start.
/// </para>
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#a-source-that-is-removed</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/StorageChangePollSchedulerTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangePollScheduleTests.cs</tests>
public sealed partial class StorageChangePollScheduler : BackgroundService, IDbMechanismOwner {
  /// <summary>What the key of every source's schedule starts with; the source's name follows.</summary>
  public const string KEY_PREFIX = "wh-storage-change-poll:";

  /// <summary>
  /// The principal the ticks run as: the framework itself, the same on every instance and at every start, so registering
  /// again is the same definition.
  /// </summary>
  internal static Guid Authority { get; } = Guid.Parse("e1c95cec-31f8-46c7-84e0-e164f973f4ca");

  private readonly StorageChangePoller _poller;
  private readonly StorageChangeOptions _options;
  private readonly Func<IScheduleManager?> _schedules;
  private readonly Func<IOnlineVersionReader?> _online;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly HashSet<string> _registered = new(StringComparer.Ordinal);

  /// <summary>Creates the scheduler.</summary>
  /// <param name="poller">Knows which sources this instance polls.</param>
  /// <param name="options">The poll interval and how long the run history is kept.</param>
  /// <param name="schedules">The temporal engine, asked for when the scheduler starts; without it there is nothing to schedule.</param>
  /// <param name="online">Reads the versions of the instances online, asked for when there is a leftover; without it no leftover schedule is canceled.</param>
  /// <param name="timeProvider">The clock the wait for the next look runs on; the system clock when <see langword="null"/>.</param>
  /// <param name="logger">Logs what was registered, what was canceled and what failed.</param>
  public StorageChangePollScheduler(
      StorageChangePoller poller, IOptions<StorageChangeOptions> options, Func<IScheduleManager?> schedules,
      Func<IOnlineVersionReader?> online, TimeProvider? timeProvider, ILogger<StorageChangePollScheduler>? logger) {
    ArgumentNullException.ThrowIfNull(poller);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(schedules);
    ArgumentNullException.ThrowIfNull(online);
    _poller = poller;
    _options = options.Value;
    _schedules = schedules;
    _online = online;
    _time = timeProvider ?? TimeProvider.System;
    _logger = logger ?? NullLogger<StorageChangePollScheduler>.Instance;
  }

  /// <inheritdoc />
  public DbMechanism DbMechanism => DbMechanism.StorageChanges;

  /// <summary>Raised when a look left something to do, once the wait for the next look has begun.</summary>
  internal event Action WaitingToLookAgain = static () => { };

  /// <summary>The key of <paramref name="source"/>'s schedule.</summary>
  /// <param name="source">The source's name.</param>
  /// <returns>The key.</returns>
  public static string KeyFor(string source) => KEY_PREFIX + source;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (_schedules() is not { } schedules) {
      return;
    }
    using var wakes = new Async.WakeSet(_time, stoppingToken);
    while (!await _lookAsync(schedules, stoppingToken).ConfigureAwait(false)) {
      wakes.StartTimeout(_options.PollInterval);
      WaitingToLookAgain();
      if ((await wakes.WaitAsync().ConfigureAwait(false)).IsStopped) {
        return;
      }
    }
  }

  // Registers what is missing and cancels what is left over. Returns whether nothing is left to do.
  private async Task<bool> _lookAsync(IScheduleManager schedules, CancellationToken cancellationToken) {
    try {
      foreach (var source in _poller.Sources.Where(source => !_registered.Contains(source))) {
        var handle = await schedules.CreateAsync(_definitionOf(source), cancellationToken).ConfigureAwait(false);
        _registered.Add(source);
        LogScheduled(_logger, source, _options.PollInterval, handle.NextFireAt);
      }
      return await _cancelLeftoversAsync(schedules, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
      LogFailed(_logger, ex, _options.PollInterval);
      return false;
    }
  }

  private async Task<bool> _cancelLeftoversAsync(IScheduleManager schedules, CancellationToken cancellationToken) {
    var found = await schedules.FindByEventTypeAsync(StorageChangePollDue.PinnedTypeId, cancellationToken).ConfigureAwait(false);
    var leftovers = found.Where(_isLeftover).ToList();
    if (leftovers.Count == 0) {
      return true;
    }
    if (!await _oneVersionServesAsync(cancellationToken).ConfigureAwait(false)) {
      foreach (var leftover in leftovers) {
        LogLeftoverKept(_logger, leftover.Key!, _options.PollInterval);
      }
      return false;
    }
    foreach (var leftover in leftovers) {
      if (await schedules.CancelAsync(leftover.ScheduleId, expectedVersion: null, cancellationToken).ConfigureAwait(false)) {
        LogLeftoverCanceled(_logger, leftover.Key!);
      }
    }
    return true;
  }

  // Whether a schedule can still fire for a source this instance does not poll. Only the keys this class gives: a schedule
  // the application set for the same event is the application's.
  private bool _isLeftover(ScheduleSummary schedule) =>
    schedule.Status is ScheduleStatus.Active or ScheduleStatus.Paused
    && schedule.Key is { } key && key.StartsWith(KEY_PREFIX, StringComparison.Ordinal)
    && !_registered.Contains(key[KEY_PREFIX.Length..]);

  // Whether every instance online runs one version of the library and of the application. None seen, not even this one,
  // is an answer that says nothing, so it is not one version.
  private async Task<bool> _oneVersionServesAsync(CancellationToken cancellationToken) {
    if (_online() is not { } reader) {
      return false;
    }
    var online = await reader.ReadOnlineAsync(cancellationToken).ConfigureAwait(false);
    return online.Select(static o => (o.LibraryVersion, o.ApplicationVersion)).Distinct().Count() == 1;
  }

  private ScheduleDefinition _definitionOf(string source) {
    var tick = StorageChangePollDue.For(source);
    return new ScheduleDefinition {
      Key = KeyFor(source),
      StreamId = tick.StreamId,
      Kind = RecurrenceKind.Interval,
      Interval = _options.PollInterval,
      EventType = TypeNameFormatter.Format(typeof(StorageChangePollDue)),
      EventDataJson = JsonSerializer.Serialize(tick, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(StorageChangePollDue))),
      AuthorityPrincipalId = Authority,
      // A poll that outlasts the interval is not followed by a queue of ticks: the next one reads what they would have.
      SkipWhilePending = true,
      RunRetention = _options.PollRunRetention,
    };
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Storage changes: source {Source} is read every {Interval} by a schedule (next at {NextFireAt:O})")]
  static partial void LogScheduled(ILogger logger, string source, TimeSpan interval, DateTimeOffset nextFireAt);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Storage changes: schedule '{Key}' reads a source that is no longer configured; it is canceled")]
  static partial void LogLeftoverCanceled(ILogger logger, string key);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Storage changes: schedule '{Key}' reads a source this instance does not configure, and it cannot tell that every instance online runs one version, so the schedule is kept; it looks again in {Interval}")]
  static partial void LogLeftoverKept(ILogger logger, string key, TimeSpan interval);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Storage changes: registering the schedules of the polled sources, or removing those of sources no longer configured, failed; it is tried again in {Interval}")]
  static partial void LogFailed(ILogger logger, Exception exception, TimeSpan interval);
}
