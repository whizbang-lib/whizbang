// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Dispatch;

namespace Whizbang.Core.StorageChanges;

/// <summary>Publishes one storage change event (#3241). The default publishes it through the dispatcher.</summary>
/// <docs>fundamentals/storage/storage-change-events#how-a-change-becomes-an-event</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/DispatcherStorageChangePublisherTests.cs</tests>
public interface IStorageChangePublisher {
  /// <summary>Publishes <paramref name="change"/>; returns once the dispatcher accepted it.</summary>
  /// <param name="change">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="IStorageChangePublisher"/> (#3241): each event is published through the service's
/// <see cref="IDispatcher"/>, in a scope of its own, by its concrete type, so its receptors, perspectives and routes see
/// it like any event the service publishes. It is published as the system, for no one tenant: no caller's request made the
/// change, and the provider does not say whose it is, so a service that requires a caller of every message would otherwise
/// refuse it. A handler that knows which tenant an object belongs to acts for that tenant.
/// </summary>
/// <param name="scopes">Creates the scope each event is published in.</param>
/// <docs>fundamentals/storage/storage-change-events#how-a-change-becomes-an-event</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/DispatcherStorageChangePublisherTests.cs</tests>
public sealed class DispatcherStorageChangePublisher(IServiceScopeFactory scopes) : IStorageChangePublisher {
  /// <inheritdoc />
  /// <exception cref="InvalidOperationException">No <see cref="IDispatcher"/> is registered.</exception>
  public async Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(change);
    await using var scope = scopes.CreateAsyncScope();
    var dispatcher = scope.ServiceProvider.GetService<IDispatcher>() ?? throw new InvalidOperationException(
      $"No {nameof(IDispatcher)} is registered, so the storage change {change.ProviderEventId} of {change.Location} cannot be published. "
      + "Register Whizbang with AddWhizbang().");
    _ = await _publishAsync(dispatcher.AsSystem().ForAllTenants(), change).ConfigureAwait(false);
  }

  /// <summary>Publishes by the concrete type (no reflection), so routing and the event store see the real event.</summary>
  private static Task<IDeliveryReceipt> _publishAsync(DispatcherSecurityBuilder dispatcher, IStorageChangeEvent change) => change switch {
    StorageObjectCreated e => dispatcher.PublishAsync(e),
    StorageObjectContentUpdated e => dispatcher.PublishAsync(e),
    StorageObjectPropertiesChanged e => dispatcher.PublishAsync(e),
    StorageObjectDeleted e => dispatcher.PublishAsync(e),
    StorageObjectRenamed e => dispatcher.PublishAsync(e),
    StorageContainerCreated e => dispatcher.PublishAsync(e),
    StorageContainerDeleted e => dispatcher.PublishAsync(e),
    _ => throw new ArgumentException(
      "Unknown storage change event " + TypeNameFormatter.DisplayName(change.GetType()) + "; a source reports a StorageChange, and the reader makes its event.",
      nameof(change)),
  };
}

/// <summary>What one read of a source did (#3241), raised by the worker after every read.</summary>
/// <param name="Source">The source's name.</param>
/// <param name="Read">How many changes the source returned.</param>
/// <param name="Dispatched">How many were dispatched as events.</param>
/// <param name="Duplicates">How many were already dispatched (a redelivery, or a read again after a restart) and were not dispatched again.</param>
/// <param name="Unwatched">How many no watch wanted.</param>
/// <param name="Cursor">The position saved after the read; <see langword="null"/> for a source with none.</param>
/// <docs>fundamentals/storage/storage-change-events#monitoring</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeReaderTests.cs</tests>
public sealed record StorageChangePass(string Source, int Read, int Dispatched, int Duplicates, int Unwatched, string? Cursor);

/// <summary>
/// Reads one source and dispatches what its watches want (#3241), one batch per <see cref="ReadNextAsync"/>: resumes at
/// the saved position, skips a change whose provider id was already dispatched, publishes the rest as events in the
/// order read, remembers each as it is published, acknowledges the batch and saves the position after it. The worker
/// calls it while it holds the source's lock, so one instance of the fleet reads each source.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeReaderTests.cs</tests>
public sealed class StorageChangeReader {
  private readonly StorageChangeOptions _options;
  private readonly IStorageChangeLedger _ledger;
  private readonly IStorageChangePublisher _publisher;
  private readonly TimeProvider _time;
  private readonly (StorageChangeWatch Watch, StorageChangeCapabilities Kinds)[] _watches;
  private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

  /// <summary>How often the dispatched ids older than the deduplication window are forgotten.</summary>
  public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

  /// <summary>Creates the reader of <paramref name="source"/>.</summary>
  /// <param name="source">The source.</param>
  /// <param name="options">The watches and settings; the watches whose source this is are its.</param>
  /// <param name="ledger">Where its position and dispatched ids are kept.</param>
  /// <param name="publisher">Publishes each event.</param>
  /// <param name="timeProvider">The clock; the system clock when <see langword="null"/>.</param>
  /// <param name="sources">Every registered source, to tell which watches are this one's; just this source when <see langword="null"/>.</param>
  public StorageChangeReader(
      IStorageChangeSource source, StorageChangeOptions options, IStorageChangeLedger ledger, IStorageChangePublisher publisher,
      TimeProvider? timeProvider = null, IReadOnlyCollection<IStorageChangeSource>? sources = null) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(ledger);
    ArgumentNullException.ThrowIfNull(publisher);
    Source = source;
    _options = options;
    _ledger = ledger;
    _publisher = publisher;
    _time = timeProvider ?? TimeProvider.System;
    var all = sources ?? [source];
    _watches = [.. options.Watches.Values
      .Where(w => ReferenceEquals(StorageChangeOptions.SourceFor(w, all), source))
      .Select(w => (w, w.KindsFrom(source)))];
  }

  /// <summary>The source read.</summary>
  public IStorageChangeSource Source { get; }

  /// <summary>Whether any watch reads this source; a reader with none is never run.</summary>
  public bool HasWatches => _watches.Length > 0;

  /// <summary>Reads and dispatches the next batch.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the read did.</returns>
  public async Task<StorageChangePass> ReadNextAsync(CancellationToken cancellationToken) {
    var name = Source.Name;
    var cursor = await _ledger.ReadCursorAsync(name, cancellationToken).ConfigureAwait(false);
    var batch = await Source.ReadAsync(cursor, _options.BatchSize, cancellationToken).ConfigureAwait(false);
    var wanted = batch.Changes.Where(_isWatched).ToList();
    var seen = new HashSet<string>(
      wanted.Count == 0 ? [] : await _ledger.FindDispatchedAsync(name, [.. wanted.Select(static c => c.ProviderEventId).Distinct(StringComparer.Ordinal)],
        cancellationToken).ConfigureAwait(false),
      StringComparer.Ordinal);
    var dispatched = 0;
    foreach (var change in wanted) {
      // Seen: dispatched before (a redelivery, or the batch read again after a failure), or earlier in this batch.
      if (!seen.Add(change.ProviderEventId)) {
        continue;
      }
      await _publisher.PublishAsync(change.ToEvent(name), cancellationToken).ConfigureAwait(false);
      // Remembered as soon as it is published, so a failure later in the batch does not publish it again on the retry.
      await _ledger.MarkDispatchedAsync(name, change.ProviderEventId, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
      dispatched++;
    }
    await Source.AcknowledgeAsync(batch, cancellationToken).ConfigureAwait(false);
    if (batch.Cursor is { } next && !string.Equals(next, cursor, StringComparison.Ordinal)) {
      await _ledger.SaveCursorAsync(name, next, cancellationToken).ConfigureAwait(false);
    }
    await _pruneAsync(cancellationToken).ConfigureAwait(false);
    return new StorageChangePass(name, batch.Changes.Count, dispatched, wanted.Count - dispatched, batch.Changes.Count - wanted.Count, batch.Cursor);
  }

  private bool _isWatched(StorageChange change) {
    foreach (var (watch, kinds) in _watches) {
      if (watch.Matches(change, kinds)) {
        return true;
      }
    }
    return false;
  }

  // Forgets the ids dispatched before the deduplication window, at most once per PruneInterval.
  private async Task _pruneAsync(CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    if (now - _lastPrune < PruneInterval) {
      return;
    }
    _lastPrune = now;
    _ = await _ledger.ForgetDispatchedAsync(Source.Name, now - _options.DeduplicationWindow, cancellationToken).ConfigureAwait(false);
  }
}
