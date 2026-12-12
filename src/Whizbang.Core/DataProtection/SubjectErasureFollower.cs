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
/// <param name="store">The service's key store, which keeps the feed.</param>
/// <param name="cache">This instance's key cache, which each erasure's keys are dropped from.</param>
/// <param name="options">How often to poll, and how many entries a read takes.</param>
/// <param name="ledger">The service's ledger, or <see langword="null"/> when the storage driver keeps none: then the
/// follower only drops cached keys.</param>
/// <param name="cascade">The service's cascade, or <see langword="null"/> when there is none.</param>
/// <param name="signals">The signal bus that rings the service's other instances, or <see langword="null"/>.</param>
/// <param name="timeProvider">The clock the poll interval runs on.</param>
/// <param name="logger">Logs each failed poll.</param>
public sealed partial class SubjectErasureFollower(
    ISubjectKeyStore store, ISubjectKeyCache cache, IOptions<SubjectErasureFollowerOptions> options,
    ISubjectErasureLedger? ledger, ISubjectErasureCascade? cascade, ISignalBus? signals, TimeProvider? timeProvider,
    ILogger<SubjectErasureFollower>? logger) : BackgroundService, RunControl.IObeysRunPermit {
  private readonly ISubjectKeyStore _store = store ?? throw new ArgumentNullException(nameof(store));
  private readonly ISubjectKeyCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));
  private readonly SubjectErasureFollowerOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
  private readonly ISubjectErasureLedger? _ledger = ledger;
  private readonly ISubjectErasureCascade? _cascade = cascade;
  private readonly ISignalBus? _signals = signals;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private readonly ILogger _logger = logger ?? NullLogger<SubjectErasureFollower>.Instance;
  private readonly SemaphoreSlim _pollGate = new(1, 1);
  private readonly Async.WakeSignal _ring = new();
  private long _evictedThrough = -1;
  private readonly Lock _headGate = new();
  private long _headSeen;
  private SubjectErasureFollowerFault? _fault;
  private long? _cascading;

  /// <summary>
  /// The run permit the cascade obeys: an instance standing down, paused or stopping cascades nothing (it still drops
  /// cached keys, which takes no work).
  /// </summary>
  public RunControl.WhizbangRunPermit RunPermit { get; } = new();

  /// <summary>
  /// Awaited once, before the hosted worker's first poll (#3018): a key store that prepares itself at startup (the key
  /// database creates its tables in a startup step) is not asked for the feed before it is ready, so a starting service
  /// does not log a failed poll, or report a degraded erasure component, for a store that was only not there yet. The
  /// registration sets it from the <see cref="SubjectErasureFollowerPrerequisite"/>s the provider registered; with none
  /// the first poll runs at once. <see cref="PollAsync"/> called directly never waits.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/DataProtection/SubjectErasureFollowerLoopTests.cs:TheFirstPoll_WaitsForTheKeyStoreToBeReady_AndStoppingMeanwhileEndsTheWorkerAsync</tests>
  public Func<CancellationToken, Task>? BeforeFirstPoll { get; init; }

  /// <summary>The last feed sequence whose keys this instance has dropped from its cache; -1 before the first poll.</summary>
  public long EvictedThrough => Interlocked.Read(ref _evictedThrough);

  /// <summary>
  /// Raised after every poll that completed, with the feed sequence evicted through and the service's cursor after it:
  /// the signal a test or a health check waits on, never a timer.
  /// </summary>
  public event Action<SubjectErasureFollowerProgress>? Polled;

  /// <summary>
  /// Why the last poll failed, and since when it has been failing, or <see langword="null"/> once a poll completes: a key
  /// store this instance cannot reach, or an erasure whose cascade keeps failing (a perspective that cannot fold a redacted
  /// value, for example). <see cref="SubjectErasureHealthSource"/> reports it as degraded.
  /// </summary>
  public SubjectErasureFollowerFault? Fault => Volatile.Read(ref _fault);

  /// <summary>Raised after every poll that failed, with why; the next poll tries again.</summary>
  public event Action<Exception>? PollFailed;

  /// <summary>
  /// Runs one poll: drops the keys of every erasure this instance has not seen from its cache, then cascades every
  /// erasure the service has not cascaded, while this instance holds the service's claim. Polls never overlap.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Where this instance and the service stand after the poll.</returns>
  public async Task<SubjectErasureFollowerProgress> PollAsync(CancellationToken cancellationToken = default) {
    await _pollGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      try {
        var head = await _store.GetErasureSequenceAsync(cancellationToken).ConfigureAwait(false);
        _settleHeadSeen(head);
        await _evictAsync(head, cancellationToken).ConfigureAwait(false);
        long? cursor = null;
        if (_ledger is not null) {
          cursor = _cascade is null
            ? await _ledger.GetCursorAsync(cancellationToken).ConfigureAwait(false)
            : await _cascadeAsync(_ledger, _cascade, head, cancellationToken).ConfigureAwait(false);
        }
        var progress = new SubjectErasureFollowerProgress(head, EvictedThrough, cursor);
        Volatile.Write(ref _fault, null);
        Polled?.Invoke(progress);
        return progress;
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        _recordFault(ex);
        throw;
      }
    } finally {
      _pollGate.Release();
    }
  }

  /// <summary>
  /// Tells the follower the feed's head is at least <paramref name="sequence"/> (#2852): a key store that reports its head
  /// with each answer, such as the central service, calls this, so an erasure is pulled at once instead of at the next
  /// poll, and so does the central service's broker notification (<see cref="SubjectErasureNotice"/>, #3066). A head above
  /// any this follower has seen wakes it; one it already knows, or an older one, does nothing. Each poll then settles on
  /// the head the feed itself reports, so a head the feed does not have never silences a later one. The poll stays the
  /// fallback: a service that never calls this still follows the feed.
  /// </summary>
  /// <param name="sequence">The head the key store reported.</param>
  /// <returns>Whether the follower was woken.</returns>
  /// <docs>fundamentals/security/central-service#the-erasure-feed</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureFollowerTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/DataProtection/SubjectErasureFollowerLoopTests.cs</tests>
  public bool SequenceSeen(long sequence) {
    if (!_raiseHeadSeen(sequence)) {
      return false;
    }
    _ring.Set();
    return true;
  }

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    using var subscription = _signals?.Subscribe<SubjectErasedSignal>(_onErased);
    if (BeforeFirstPoll is { } storeReady) {
      try {
        await storeReady(stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        return;
      }
    }
    using var wakes = new Async.WakeSet(_time, stoppingToken);
    wakes.Add(_ring);
    while (true) {
      // The interval runs from the poll's start, and a ring that arrives while the poll runs ends the wait after it.
      wakes.StartTimeout(_options.PollInterval);
      try {
        await PollAsync(stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        return;
      } catch (Exception ex) {
        LogPollFailed(_logger, ex, _options.PollInterval.TotalSeconds);
        PollFailed?.Invoke(ex);
      }
      if ((await wakes.WaitAsync().ConfigureAwait(false)).IsStopped) {
        return;
      }
    }
  }

  // Drops the keys of every erasure after the last one seen, up to the head. The first poll starts from the service's
  // cursor (the cache was empty before it), or from the start of the feed when there is no ledger.
  private async Task _evictAsync(long head, CancellationToken cancellationToken) {
    var through = EvictedThrough;
    if (through < 0) {
      through = _ledger is null ? 0 : await _ledger.GetCursorAsync(cancellationToken).ConfigureAwait(false);
    }
    while (through < head) {
      var page = await _store.ReadErasuresAsync(through, _options.BatchSize, cancellationToken).ConfigureAwait(false);
      if (page.Count == 0) {
        break;
      }
      foreach (var erasure in page) {
        _cache.Revoke(erasure.Removed);
        through = erasure.Sequence;
      }
    }
    Interlocked.Exchange(ref _evictedThrough, Math.Max(through, 0));
  }

  // Cascades each erasure after the service's cursor, one claim per erasure, while this instance wins the claim.
  private async Task<long> _cascadeAsync(ISubjectErasureLedger ledger, ISubjectErasureCascade cascade, long head, CancellationToken cancellationToken) {
    // #2045: the claim is taken inside a hold of the run permit, so a stand-down, pause or stop takes no erasure's work.
    using var hold = await RunPermit.EnterAsync(cancellationToken).ConfigureAwait(false);
    while (true) {
      var claim = await ledger.TryClaimAsync(cancellationToken).ConfigureAwait(false);
      if (claim is null) {
        return await ledger.GetCursorAsync(cancellationToken).ConfigureAwait(false);
      }
      await using (claim.ConfigureAwait(false)) {
        if (claim.Cursor >= head) {
          return claim.Cursor;
        }
        var next = await _store.ReadErasuresAsync(claim.Cursor, 1, cancellationToken).ConfigureAwait(false);
        if (next.Count == 0) {
          return claim.Cursor;
        }
        var erasure = next[0];
        // The service's other instances drop the keys before the rebuild reads them.
        if (_signals is { IsConfigured: true } bus) {
          await bus.PublishAsync(new SubjectErasedSignal(
            erasure.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        _cascading = erasure.Sequence;
        var outcome = await cascade.CascadeAsync(erasure, cancellationToken).ConfigureAwait(false);
        await claim.CompleteAsync(erasure, outcome, cancellationToken).ConfigureAwait(false);
        _cascading = null;
      }
    }
  }

  // #3066: the head the feed itself reported is what the follower knows from now on, even when a notification named a
  // higher one the feed does not have: the next real head above it must still wake the follower.
  private void _settleHeadSeen(long head) {
    lock (_headGate) {
      _headSeen = head;
    }
  }

  // Raises the highest head known to sequence; whether it was higher.
  private bool _raiseHeadSeen(long sequence) {
    lock (_headGate) {
      if (sequence <= _headSeen) {
        return false;
      }
      _headSeen = sequence;
      return true;
    }
  }

  // The first failure dates the fault; while the same erasure keeps failing (or the poll itself), it keeps that date.
  private void _recordFault(Exception failure) {
    var stalledAt = _cascading;
    _cascading = null;
    var earlier = Volatile.Read(ref _fault);
    var since = earlier is not null && earlier.StalledAt == stalledAt ? earlier.Since : _time.GetUtcNow();
    Volatile.Write(ref _fault, new SubjectErasureFollowerFault(stalledAt, failure.Message, since));
  }

  private ValueTask _onErased(SubjectErasedSignal signal) {
    _ = signal;
    _ring.Set();
    return ValueTask.CompletedTask;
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

/// <summary>Why the erasure follower's polls are failing (#2980).</summary>
/// <param name="StalledAt">The erasure whose cascade keeps failing, or <see langword="null"/> when the poll itself fails
/// (the key store or the service's database cannot be reached).</param>
/// <param name="Reason">The last failure's message.</param>
/// <param name="Since">When the polls started failing, on the follower's clock.</param>
/// <docs>fundamentals/security/subject-data-protection#a-stalled-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureFollowerTests.cs</tests>
public sealed record SubjectErasureFollowerFault(long? StalledAt, string Reason, DateTimeOffset Since);

/// <summary>
/// Something a key store provider needs done before the erasure follower's first poll (#3018): the key database
/// registers one that completes once its startup step has created its tables. The follower's hosted worker awaits every
/// registered prerequisite before it first asks the store for the feed.
/// </summary>
/// <param name="WhenReady">Completes when the provider's store can be asked for the feed.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyDatabaseRegistrationTests.cs</tests>
public sealed record SubjectErasureFollowerPrerequisite(Func<CancellationToken, Task> WhenReady);
