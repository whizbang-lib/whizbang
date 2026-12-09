// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Signals;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Follows the key store's erasure feed in every instance of a service (#2980). Each poll drops the keys of every new
/// erasure from this instance's cache, then, when the service's storage driver keeps a ledger, cascades each erasure the
/// service has not cascaded yet: one instance per service at a time, claimed through the ledger, so each erasure is
/// cascaded once per service. A service that was down resumes from its ledger's cursor when it starts.
/// </summary>
/// <remarks>
/// <para>
/// The poll runs every <see cref="SubjectErasureFollowerOptions.PollInterval"/>, and at once when another instance
/// rings it with a <see cref="SubjectErasedSignal"/>: the instance that cascades an erasure rings the others before it
/// starts, so they drop the keys before the rebuild reads them.
/// </para>
/// <para>
/// Unavailable is not erased: a poll that cannot reach the key store, or a cascade that fails, changes nothing it has
/// not finished, leaves the cursor where it was, and is tried again at the next poll. Only a key the store answered for
/// as destroyed is ever treated as erased.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureFollowerTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/DataProtection/SubjectErasureFollowerLoopTests.cs</tests>
public sealed partial class SubjectErasureFollower : BackgroundService {
  private readonly ISubjectKeyStore _store;
  private readonly ISubjectKeyCache _cache;
  private readonly SubjectErasureFollowerOptions _options;
  private readonly ISubjectErasureLedger? _ledger;
  private readonly ISubjectErasureCascade? _cascade;
  private readonly ISignalBus? _signals;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly SemaphoreSlim _pollGate = new(1, 1);
  private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private long _evictedThrough = -1;

  /// <summary>Creates the follower.</summary>
  /// <param name="store">The service's key store, which keeps the feed.</param>
  /// <param name="cache">This instance's key cache, which each erasure's keys are dropped from.</param>
  /// <param name="options">How often to poll, and how many entries a read takes.</param>
  /// <param name="ledger">The service's ledger, or <see langword="null"/> when the storage driver keeps none: then the
  /// follower only drops cached keys.</param>
  /// <param name="cascade">The service's cascade, or <see langword="null"/> when there is none.</param>
  /// <param name="signals">The signal bus that rings the service's other instances, or <see langword="null"/>.</param>
  /// <param name="timeProvider">The clock the poll interval runs on.</param>
  /// <param name="logger">Logs each failed poll.</param>
  public SubjectErasureFollower(
      ISubjectKeyStore store, ISubjectKeyCache cache, IOptions<SubjectErasureFollowerOptions> options,
      ISubjectErasureLedger? ledger, ISubjectErasureCascade? cascade, ISignalBus? signals, TimeProvider? timeProvider,
      ILogger<SubjectErasureFollower>? logger) {
    _store = store ?? throw new ArgumentNullException(nameof(store));
    _cache = cache ?? throw new ArgumentNullException(nameof(cache));
    _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    _ledger = ledger;
    _cascade = cascade;
    _signals = signals;
    _time = timeProvider ?? TimeProvider.System;
    _logger = logger ?? NullLogger<SubjectErasureFollower>.Instance;
  }

  /// <summary>The last feed sequence whose keys this instance has dropped from its cache; -1 before the first poll.</summary>
  public long EvictedThrough => Interlocked.Read(ref _evictedThrough);

  /// <summary>
  /// Raised after every poll that completed, with the feed sequence evicted through and the service's cursor after it:
  /// the signal a test or a health check waits on, never a timer.
  /// </summary>
  public event Action<SubjectErasureFollowerProgress>? Polled;

  /// <summary>Raised after every poll that failed, with why; the next poll tries again.</summary>
  public event Action<Exception>? PollFailed;

  /// <summary>Runs one poll.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Where this instance and the service stand after the poll.</returns>
  public Task<SubjectErasureFollowerProgress> PollAsync(CancellationToken cancellationToken = default) =>
    throw new NotImplementedException($"{_store}{_cache}{_options}{_ledger}{_cascade}{_signals}{_time}{_logger}{_pollGate}{_wake}");

  /// <inheritdoc />
  protected override Task ExecuteAsync(CancellationToken stoppingToken) {
    LogPollFailed(_logger, new NotImplementedException(), 0);
    Polled?.Invoke(new SubjectErasureFollowerProgress(0, 0, null));
    PollFailed?.Invoke(new NotImplementedException());
    throw new NotImplementedException();
  }

  /// <inheritdoc />
  public override void Dispose() {
    _pollGate.Dispose();
    base.Dispose();
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Erasure feed: the poll failed and nothing it had not finished changed; it is tried again in {Seconds}s")]
  static partial void LogPollFailed(ILogger logger, Exception exception, double seconds);
}

/// <summary>Where one instance and its service stand in the key store's erasure feed after a poll.</summary>
/// <param name="Head">The feed's head sequence when the poll read it.</param>
/// <param name="EvictedThrough">The last sequence whose keys this instance has dropped from its cache.</param>
/// <param name="Cursor">The last sequence the service has cascaded, or <see langword="null"/> when it keeps no ledger.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureFollowerTests.cs</tests>
public sealed record SubjectErasureFollowerProgress(long Head, long EvictedThrough, long? Cursor);
