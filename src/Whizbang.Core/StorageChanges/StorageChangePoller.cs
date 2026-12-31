// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.StorageChanges;

/// <summary>How one poll of a storage change source ended (#3241).</summary>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangePollerTests.cs</tests>
public enum StorageChangePollOutcome {
  /// <summary>The source had nothing more.</summary>
  CaughtUp = 0,

  /// <summary>
  /// It read <see cref="StorageChangeOptions.MaxBatchesPerPoll"/> batches and stopped; the next tick goes on from there.
  /// </summary>
  LimitReached = 1,

  /// <summary>Another reader saved the source's position first; that one goes on, and this one stopped.</summary>
  Overtaken = 2,

  /// <summary>A read failed; it was logged, and the next tick reads again from the saved position.</summary>
  Failed = 3,

  /// <summary>The source is not one this instance polls, so nothing was read.</summary>
  NotConfigured = 4,
}

/// <summary>What one poll of a source did (#3241).</summary>
/// <param name="Source">The source's name, as the tick gave it.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="Batches">How many batches were read.</param>
/// <param name="Changes">How many changes they held.</param>
/// <param name="Dispatched">How many of those were dispatched as events.</param>
/// <docs>fundamentals/storage/storage-change-events#monitoring</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangePollerTests.cs</tests>
public sealed record StorageChangePoll(string Source, StorageChangePollOutcome Outcome, int Batches, int Changes, int Dispatched);

/// <summary>
/// Reads the polled storage change sources (#3241): those a watch reads that neither push their changes nor are called by
/// their provider, such as a change feed. A schedule per source fires a <see cref="StorageChangePollDue"/> every
/// <see cref="StorageChangeOptions.PollInterval"/>, on one instance, whose receptor calls <see cref="PollAsync"/>.
/// </summary>
/// <remarks>
/// Nothing here keeps two polls of one source apart, and nothing needs to: the save step
/// (<see cref="StorageChangeSaveStep"/>) lets one of two readers move the position, and the other stops.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangePollerTests.cs</tests>
public sealed partial class StorageChangePoller {
  private readonly Dictionary<string, StorageChangeReader> _readers;
  private readonly int _maxBatches;
  private readonly ILogger _logger;

  /// <summary>Creates the poller.</summary>
  /// <param name="sources">The registered sources; those it does not poll are passed over.</param>
  /// <param name="options">The watches and the settings.</param>
  /// <param name="services">What each source's position is read from and its changes are saved through.</param>
  /// <param name="timeProvider">The clock; the system clock when <see langword="null"/>.</param>
  /// <param name="logger">Logs a failed read, a limit reached, and a tick of a source this instance does not poll.</param>
  public StorageChangePoller(
      IEnumerable<IStorageChangeSource> sources, IOptions<StorageChangeOptions> options, StorageChangeSaveServices services,
      TimeProvider? timeProvider, ILogger<StorageChangePoller>? logger) {
    ArgumentNullException.ThrowIfNull(sources);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(services);
    IStorageChangeSource[] all = [.. sources];
    _readers = all.Where(IsPolled)
      .Select(source => new StorageChangeReader(source, options.Value, services, timeProvider, all))
      .Where(static reader => reader.HasWatches)
      .ToDictionary(static reader => reader.Source.Name, StringComparer.Ordinal);
    _maxBatches = options.Value.MaxBatchesPerPoll;
    _logger = logger ?? NullLogger<StorageChangePoller>.Instance;
  }

  /// <summary>Raised after every poll, with what it did: the signal a test or a monitor waits on.</summary>
  public event Action<StorageChangePoll> Polled = static _ => { };

  /// <summary>The names of the sources this instance polls: each has a schedule. Empty with no watch.</summary>
  public IReadOnlyCollection<string> Sources => _readers.Keys;

  /// <summary>
  /// Whether <paramref name="source"/> is read on a schedule: it neither pushes its changes, which any instance receives as
  /// they come (<see cref="StorageChangeWorker"/>), nor is called by its provider (<see cref="IStorageChangeWebhookSource"/>).
  /// </summary>
  /// <param name="source">The source.</param>
  /// <returns>Whether it is polled.</returns>
  public static bool IsPolled(IStorageChangeSource source) {
    ArgumentNullException.ThrowIfNull(source);
    return source is not IStorageChangeWebhookSource && !source.Capabilities.HasFlag(StorageChangeCapabilities.Push);
  }

  /// <summary>
  /// Reads <paramref name="source"/> from its saved position until it has nothing more, or
  /// <see cref="StorageChangeOptions.MaxBatchesPerPoll"/> batches are read. A read that fails is logged and ends the poll
  /// without an error: what was saved stays saved, and the next tick reads on from there. A source this instance does not
  /// poll is logged, and nothing is done: it is another version's, or one whose schedule outlived it.
  /// </summary>
  /// <param name="source">The source's name.</param>
  /// <param name="cancellationToken">Cancellation token; its cancellation propagates.</param>
  /// <returns>What it did.</returns>
  public async Task<StorageChangePoll> PollAsync(string source, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(source);
    var poll = _readers.TryGetValue(source, out var reader)
      ? await _readAsync(reader, cancellationToken).ConfigureAwait(false)
      : _notConfigured(source);
    Polled(poll);
    return poll;
  }

  private StorageChangePoll _notConfigured(string source) {
    LogNotConfigured(_logger, source);
    return new StorageChangePoll(source, StorageChangePollOutcome.NotConfigured, 0, 0, 0);
  }

  private async Task<StorageChangePoll> _readAsync(StorageChangeReader reader, CancellationToken cancellationToken) {
    var poll = new StorageChangePoll(reader.Source.Name, StorageChangePollOutcome.LimitReached, 0, 0, 0);
    while (poll.Batches < _maxBatches) {
      StorageChangePass pass;
      try {
        pass = await reader.ReadNextAsync(cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
        LogReadFailed(_logger, ex, poll.Source, poll.Batches);
        return poll with { Outcome = StorageChangePollOutcome.Failed };
      }
      poll = poll with { Batches = poll.Batches + 1, Changes = poll.Changes + pass.Read, Dispatched = poll.Dispatched + pass.Dispatched };
      if (pass.PositionMoved) {
        LogOvertaken(_logger, poll.Source);
        return poll with { Outcome = StorageChangePollOutcome.Overtaken };
      }
      // A batch that held no change and yet moved the position is a stretch of the feed with nothing to report in it;
      // what follows it may hold some.
      if (pass is { Read: 0, Advanced: false }) {
        return poll with { Outcome = StorageChangePollOutcome.CaughtUp };
      }
    }
    LogLimitReached(_logger, poll.Source, poll.Batches, poll.Changes);
    return poll;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Storage changes: a poll of source {Source} is due, and this instance does not read that source, so it does nothing. The schedule is removed once every live instance runs one version that does not configure it")]
  static partial void LogNotConfigured(ILogger logger, string source);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Storage changes: reading source {Source} failed after {Batches} batches; the next tick reads it again from its saved position")]
  static partial void LogReadFailed(ILogger logger, Exception exception, string source, int batches);

  [LoggerMessage(EventId = 3, Level = LogLevel.Debug,
    Message = "Storage changes: another reader of source {Source} saved its position first; this poll stops")]
  static partial void LogOvertaken(ILogger logger, string source);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Storage changes: the poll of source {Source} stopped at its limit of {Batches} batches ({Changes} changes) with more to read; the next tick goes on from there")]
  static partial void LogLimitReached(ILogger logger, string source, int batches, int changes);
}
