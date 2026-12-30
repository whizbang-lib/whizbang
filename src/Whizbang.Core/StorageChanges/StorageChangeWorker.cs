// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Locks;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// The lock that lets one instance of the fleet read a storage change source (#3241): a session lock for the whole
/// service database, keyed by the source's name, kept alive by the reading instance. A crashed reader's holding lapses
/// with its lease and another instance takes over from the saved position.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#one-reader-per-source</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/StorageChangeWorkerTests.cs</tests>
internal abstract class StorageChangeReaderLock : ISessionLock {
  /// <inheritdoc />
  public static LockDefinition Definition { get; } = _register(
    new LockDefinition("whizbang.storage-change-reader", LockKind.Session, Order: 0, LockScope.Global));

  // Registered with the definitions the startup drift report reads, as a generated lock is.
  private static LockDefinition _register(LockDefinition definition) {
    LockDefinitionRegistry.Register(definition);
    return definition;
  }
}

/// <summary>
/// Reads every storage change source a watch names and dispatches its changes as events (#3241). Every instance runs the
/// worker; for each source, the instance that holds the source's lock reads it and the others wait, asking again every
/// <see cref="StorageChangeOptions.PollInterval"/>, so one instance of the fleet reads each source and another takes over
/// when it stops. With no watch it does nothing and ends at once. A source its provider calls
/// (<see cref="IStorageChangeWebhookSource"/>) is not read.
/// </summary>
/// <remarks>
/// A read that fails (the provider cannot be reached, a publish fails) is logged and raised on <see cref="ReadFailed"/>,
/// and read again after the poll interval from the saved position: nothing it had not dispatched is lost, and nothing it
/// had is dispatched again. The lock only spares the instances reading the same changes: the save step
/// (<see cref="StorageChangeSaveStep"/>) is what keeps a change from being dispatched twice, whoever reads.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#one-reader-per-source</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/StorageChangeWorkerTests.cs</tests>
public sealed partial class StorageChangeWorker : BackgroundService, RunControl.IObeysRunPermit {
  private readonly IReadOnlyList<IStorageChangeSource> _sources;
  private readonly StorageChangeOptions _options;
  private readonly StorageChangeSaveServices _services;
  private readonly ILocks _locks;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;

  /// <summary>Creates the worker.</summary>
  /// <param name="sources">The registered sources.</param>
  /// <param name="options">The watches and the reader's settings.</param>
  /// <param name="services">What each source's position is read from and its changes are saved through.</param>
  /// <param name="locks">The named locks, for the one-reader-per-source lock.</param>
  /// <param name="timeProvider">The clock the waits run on; the system clock when <see langword="null"/>.</param>
  /// <param name="logger">Logs which instance reads, and each failed read.</param>
  public StorageChangeWorker(
      IEnumerable<IStorageChangeSource> sources, IOptions<StorageChangeOptions> options, StorageChangeSaveServices services,
      ILocks locks, TimeProvider? timeProvider, ILogger<StorageChangeWorker>? logger) {
    ArgumentNullException.ThrowIfNull(sources);
    ArgumentNullException.ThrowIfNull(options);
    _sources = [.. sources];
    _options = options.Value;
    _services = services ?? throw new ArgumentNullException(nameof(services));
    _locks = locks ?? throw new ArgumentNullException(nameof(locks));
    _time = timeProvider ?? TimeProvider.System;
    _logger = logger ?? NullLogger<StorageChangeWorker>.Instance;
  }

  /// <summary>The run permit every read obeys: an instance standing down, paused or stopping starts no read.</summary>
  public RunControl.WhizbangRunPermit RunPermit { get; } = new();

  /// <summary>Raised with a source's name when this instance took the source's lock and starts reading it.</summary>
  public event Action<string> ReadingStarted = static _ => { };

  /// <summary>Raised with a source's name when another instance holds its lock; this one asks again after the poll interval.</summary>
  public event Action<string> HeldElsewhere = static _ => { };

  /// <summary>Raised after every read, with what it did: the signal a test or a monitor waits on.</summary>
  public event Action<StorageChangePass> Dispatched = static _ => { };

  /// <summary>
  /// Raised with a source's name and why, after a read that failed, or after asking for its lock failed (the lock store
  /// could not be reached); it is tried again after the poll interval.
  /// </summary>
  public event Action<string, Exception> ReadFailed = static (_, _) => { };

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    // A source its provider calls has nothing to read: any instance answers a call, with no reader and no lock.
    List<StorageChangeReader> readers = [.. _sources
      .Where(static source => source is not IStorageChangeWebhookSource)
      .Select(source => new StorageChangeReader(source, _options, _services, _time, _sources))
      .Where(static reader => reader.HasWatches)];
    if (readers.Count == 0) {
      return;
    }
    await Task.WhenAll(readers.Select(reader => _runAsync(reader, stoppingToken))).ConfigureAwait(false);
  }

  // One source: take its lock, or wait the poll interval and ask again while another instance holds it.
  private async Task _runAsync(StorageChangeReader reader, CancellationToken stoppingToken) {
    var name = reader.Source.Name;
    using var wakes = new Async.WakeSet(_time, stoppingToken);
    while (true) {
      // Armed before the request, so an instance told the lock is held waits a whole interval from here.
      wakes.StartTimeout(_options.PollInterval);
      ILockSession? session = null;
      try {
        // A rejecting acquire never waits, so the stop does not cancel it; the loop sees the stop as it waits.
        session = await _locks.AcquireSessionAsync<StorageChangeReaderLock>(
          name, new LockAcquireOptions { OnContention = LockContention.Reject }, CancellationToken.None).ConfigureAwait(false);
      } catch (LockContendedException) {
        LogHeldElsewhere(_logger, name);
        HeldElsewhere(name);
      } catch (Exception ex) {
        // The lock store could not be reached: nothing was read, and the lock is asked for again after the interval.
        LogAcquireFailed(_logger, ex, name, _options.PollInterval.TotalSeconds);
        ReadFailed(name, ex);
      }
      if (session is null) {
        if ((await wakes.WaitAsync().ConfigureAwait(false)).IsStopped) {
          return;
        }
        continue;
      }
      var askAgain = await _readUnderAsync(reader, session, stoppingToken).ConfigureAwait(false);
      if (!askAgain) {
        return;
      }
    }
  }

  // Reads while holding the session, then releases it. Returns whether to ask for the lock again.
  private async Task<bool> _readUnderAsync(StorageChangeReader reader, ILockSession session, CancellationToken stoppingToken) {
    await using (session.ConfigureAwait(false)) {
      LogReading(_logger, reader.Source.Name);
      ReadingStarted(reader.Source.Name);
      return await _readWhileHeldAsync(reader, session, stoppingToken).ConfigureAwait(false);
    }
  }

  // Reads while the lock is held. Returns whether to ask for the lock again (it was lost), or false when stopping.
  private async Task<bool> _readWhileHeldAsync(StorageChangeReader reader, ILockSession session, CancellationToken stoppingToken) {
    var name = reader.Source.Name;
    var push = reader.Source.Capabilities.HasFlag(StorageChangeCapabilities.Push);
    using var held = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, session.Lost);
    using var wakes = new Async.WakeSet(_time, held.Token);
    while (true) {
      // The interval runs from the read's start, so a test or a monitor that saw the pass can move the clock past it.
      wakes.StartTimeout(_options.PollInterval);
      bool idle;
      try {
        StorageChangePass pass;
        using (await RunPermit.EnterAsync(held.Token).ConfigureAwait(false)) {
          pass = await reader.ReadNextAsync(held.Token).ConfigureAwait(false);
        }
        Dispatched(pass);
        // A push source's read waits for a change itself; any other source is read again once the interval passes.
        idle = pass.Read == 0 && !push;
      } catch (OperationCanceledException) when (held.IsCancellationRequested) {
        return !stoppingToken.IsCancellationRequested;
      } catch (Exception ex) {
        LogReadFailed(_logger, ex, name, _options.PollInterval.TotalSeconds);
        ReadFailed(name, ex);
        idle = true;
      }
      if (idle && (await wakes.WaitAsync().ConfigureAwait(false)).IsStopped) {
        return !stoppingToken.IsCancellationRequested;
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Storage changes: this instance holds the reader lock of source {Source} and reads it")]
  static partial void LogReading(ILogger logger, string source);

  [LoggerMessage(EventId = 2, Level = LogLevel.Debug,
    Message = "Storage changes: another instance reads source {Source}; this one asks again after the poll interval")]
  static partial void LogHeldElsewhere(ILogger logger, string source);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Storage changes: asking for the reader lock of source {Source} failed; it is asked for again in {Seconds}s")]
  static partial void LogAcquireFailed(ILogger logger, Exception exception, string source, double seconds);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Storage changes: reading source {Source} failed; it is read again from its saved position in {Seconds}s")]
  static partial void LogReadFailed(ILogger logger, Exception exception, string source, double seconds);
}
