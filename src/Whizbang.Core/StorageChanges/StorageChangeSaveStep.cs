// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.StorageChanges;

/// <summary>What every <see cref="StorageChangeSaveStep"/> saves through (#3241), registered once for all of a service's triggers.</summary>
/// <param name="Ledger">Where positions and dispatched ids are kept, saved with the events.</param>
/// <param name="Publisher">Publishes each event.</param>
/// <param name="Scopes">Creates the scope each batch is saved in.</param>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs</tests>
public sealed record StorageChangeSaveServices(IStorageChangeLedger Ledger, IStorageChangePublisher Publisher, IServiceScopeFactory Scopes);

/// <summary>
/// The one way a batch of storage changes becomes events (#3241), whatever brought it: a poll, a queue message or a web
/// request. <see cref="SaveAsync"/> saves the events, the provider ids of their changes and the source's position in one
/// transaction, only while the position is the one the batch was read from, and acknowledges the batch to its provider only
/// after that. So correctness does not depend on who calls it, how often, or how many at once: a redelivery, overlapping
/// callers and a crash at any point neither lose a change nor dispatch it twice.
/// </summary>
/// <remarks>
/// <para>
/// Each change is published through the dispatcher with its outbox writes held (<see cref="DispatchOutboxCollector"/>, as an
/// inbox handler's are), and the held messages are stored by the ledger's save. Nothing is written until then: a crash
/// before the save leaves the batch as it was, one during it is rolled back, and one after it, before the acknowledgment,
/// delivers the batch again, where its ids are found dispatched.
/// </para>
/// <para>
/// This service's own handlers of a change run from its inbox, after the save, which stores the event there with everything
/// else (<see cref="StorageChangeOutbox"/>). So one that fails is retried and dead-lettered by itself: it holds back neither
/// its batch, nor the source's position, nor the acknowledgment.
/// </para>
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeSaveStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangeSaveTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStorageChangeSaveTests.cs</tests>
public sealed class StorageChangeSaveStep {
  private readonly StorageChangeOptions _options;
  private readonly IStorageChangeLedger _ledger;
  private readonly IStorageChangePublisher _publisher;
  private readonly StorageChangeOutbox _outbox;
  private readonly TimeProvider _time;
  private readonly (StorageChangeWatch Watch, StorageChangeCapabilities Kinds)[] _watches;
  private readonly Lock _pruneGate = new();
  private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

  /// <summary>How often the dispatched ids older than the deduplication window are forgotten.</summary>
  public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

  /// <summary>Creates the save step of <paramref name="source"/>. One instance serves concurrent callers.</summary>
  /// <param name="source">The source.</param>
  /// <param name="options">The watches and settings; the watches whose source this is are its.</param>
  /// <param name="services">What it saves through.</param>
  /// <param name="timeProvider">The clock; the system clock when <see langword="null"/>.</param>
  /// <param name="sources">Every registered source, to tell which watches are this one's; just this source when <see langword="null"/>.</param>
  public StorageChangeSaveStep(
      IStorageChangeSource source, StorageChangeOptions options, StorageChangeSaveServices services,
      TimeProvider? timeProvider = null, IReadOnlyCollection<IStorageChangeSource>? sources = null) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(services);
    Source = source;
    _options = options;
    _ledger = services.Ledger;
    _publisher = services.Publisher;
    _outbox = new StorageChangeOutbox(services.Scopes, services.Ledger);
    _time = timeProvider ?? TimeProvider.System;
    var all = sources ?? [source];
    _watches = [.. options.Watches.Values
      .Where(w => ReferenceEquals(StorageChangeOptions.SourceFor(w, all), source))
      .Select(w => (w, w.KindsFrom(source)))];
  }

  /// <summary>The source whose batches it saves.</summary>
  public IStorageChangeSource Source { get; }

  /// <summary>Whether any watch wants this source's changes.</summary>
  public bool HasWatches => _watches.Length > 0;

  /// <summary>
  /// Dispatches what the watches want of <paramref name="batch"/>, saves it, and acknowledges the batch. When it returns
  /// without <see cref="StorageChangePass.PositionMoved"/>, every wanted change of the batch is saved, by this call or an
  /// earlier one, so a caller that must answer its provider may answer that the batch was taken.
  /// </summary>
  /// <param name="batch">The batch, as the source returned it.</param>
  /// <param name="readPosition">The position it was read from; <see langword="null"/> at a source's start, or for one with no position.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it did.</returns>
  /// <remarks>
  /// A change that cannot be published stops the batch there: the changes before it are saved, without moving the position,
  /// and the failure is thrown. The batch is not acknowledged, and the next attempt dispatches only what was not saved.
  /// </remarks>
  public async Task<StorageChangePass> SaveAsync(StorageChangeBatch batch, string? readPosition, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(batch);
    var wanted = batch.Changes.Select(_asWatched).OfType<StorageChange>().ToList();
    var unwatched = batch.Changes.Count - wanted.Count;
    var seen = new HashSet<string>(
      wanted.Count == 0 ? [] : await _ledger.FindDispatchedAsync(Source.Name, [.. wanted.Select(static c => c.ProviderEventId).Distinct(StringComparer.Ordinal)],
        cancellationToken).ConfigureAwait(false),
      StringComparer.Ordinal);
    var held = new List<HeldChange>();
    Exception? failure = null;
    // Seen: dispatched before (a redelivery), or earlier in this batch.
    foreach (var change in wanted.Where(c => seen.Add(c.ProviderEventId))) {
      try {
        held.Add(new HeldChange(change.ProviderEventId, await _publishHeldAsync(change.ToEvent(Source.Name), cancellationToken).ConfigureAwait(false)));
      } catch (Exception ex) {
        failure = ex;
        break;
      }
    }
    if (failure is not null) {
      return await _keepWhatWasPublishedAsync(held, failure).ConfigureAwait(false);
    }
    var moved = !string.Equals(batch.Cursor, readPosition, StringComparison.Ordinal);
    if ((held.Count > 0 || moved) && !await _commitAsync(held, readPosition, batch.Cursor, cancellationToken).ConfigureAwait(false)) {
      return new StorageChangePass(Source.Name, batch.Changes.Count, 0, 0, unwatched, readPosition, PositionMoved: true);
    }
    await Source.AcknowledgeAsync(batch, cancellationToken).ConfigureAwait(false);
    await _pruneAsync(cancellationToken).ConfigureAwait(false);
    return new StorageChangePass(Source.Name, batch.Changes.Count, held.Count, wanted.Count - held.Count, unwatched, batch.Cursor, Advanced: moved);
  }

  // Publishes one event with its outbox writes held, and returns them. The hold and the cleared handling end with this
  // method's flow.
  private async Task<IReadOnlyList<OutboxMessage>> _publishHeldAsync(IStorageChangeEvent change, CancellationToken cancellationToken) {
    // Inside a receptor's handling (a schedule's tick), the ids of what is published derive from that handling, by position.
    // A retry of the handling reads other changes, which would take the ids of the first run's and be absorbed as repeats.
    // The provider id is what tells a repeat here, so each event gets an id of its own.
    ReceptorHandling.Leave();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    await _publisher.PublishAsync(change, cancellationToken).ConfigureAwait(false);
    return holding.Release();
  }

  // Saves the held changes; one another caller dispatched meanwhile is dropped, with what was held for it, and the rest is
  // saved again. False when the position moved: nothing was saved.
  private async Task<bool> _commitAsync(List<HeldChange> held, string? readPosition, string? nextPosition, CancellationToken cancellationToken) {
    while (true) {
      var result = await _outbox.SaveAsync(new StorageChangeSave {
        Source = Source.Name,
        ReadPosition = readPosition,
        NextPosition = nextPosition,
        ProviderEventIds = [.. held.Select(static h => h.ProviderEventId)],
        DispatchedAt = _time.GetUtcNow(),
        Messages = [.. held.SelectMany(static h => h.Messages)],
      }, cancellationToken).ConfigureAwait(false);
      if (result.Outcome != StorageChangeSaveOutcome.AlreadyDispatched) {
        return result.Outcome == StorageChangeSaveOutcome.Saved;
      }
      held.RemoveAll(h => result.AlreadyDispatched.Contains(h.ProviderEventId, StringComparer.Ordinal));
    }
  }

  // Saves the changes published before the one that failed, without moving the position, then throws the failure. Not
  // canceled with the caller: the failure is one change's, and the changes before it are not held back by it.
  private async Task<StorageChangePass> _keepWhatWasPublishedAsync(List<HeldChange> held, Exception failure) {
    if (held.Count > 0) {
      try {
        _ = await _commitAsync(held, readPosition: null, nextPosition: null, CancellationToken.None).ConfigureAwait(false);
      } catch (Exception saveFailure) {
        throw new AggregateException(failure, saveFailure);
      }
    }
    // Rethrown with its original stack trace.
    return await Task.FromException<StorageChangePass>(failure).ConfigureAwait(false);
  }

  // The change as the watches receive it, or null when none wants it. The first that matches decides for all: two that
  // match one write and want different events are refused at start.
  private StorageChange? _asWatched(StorageChange change) {
    foreach (var (watch, kinds) in _watches) {
      if (watch.Matches(change, kinds)) {
        return watch.AsWatched(change);
      }
    }
    return null;
  }

  // Forgets the ids dispatched before the deduplication window, at most once per PruneInterval.
  private async Task _pruneAsync(CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    lock (_pruneGate) {
      if (now - _lastPrune < PruneInterval) {
        return;
      }
      _lastPrune = now;
    }
    _ = await _ledger.ForgetDispatchedAsync(Source.Name, now - _options.DeduplicationWindow, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>A published change and the outbox messages held for it.</summary>
  private sealed record HeldChange(string ProviderEventId, IReadOnlyList<OutboxMessage> Messages);
}
