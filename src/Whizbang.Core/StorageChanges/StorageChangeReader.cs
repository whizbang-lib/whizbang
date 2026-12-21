// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163 // RED: stubs until the GREEN commit

using Microsoft.Extensions.DependencyInjection;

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
/// it like any event the service publishes.
/// </summary>
/// <param name="scopes">Creates the scope each event is published in.</param>
/// <docs>fundamentals/storage/storage-change-events#how-a-change-becomes-an-event</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/DispatcherStorageChangePublisherTests.cs</tests>
public sealed class DispatcherStorageChangePublisher(IServiceScopeFactory scopes) : IStorageChangePublisher {
  /// <inheritdoc />
  /// <exception cref="InvalidOperationException">No <see cref="IDispatcher"/> is registered.</exception>
  public Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) => throw new NotImplementedException();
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
  }

  /// <summary>The source read.</summary>
  public IStorageChangeSource Source { get; }

  /// <summary>Whether any watch reads this source; a reader with none is never run.</summary>
  public bool HasWatches => throw new NotImplementedException();

  /// <summary>Reads and dispatches the next batch.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the read did.</returns>
  public Task<StorageChangePass> ReadNextAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
}
