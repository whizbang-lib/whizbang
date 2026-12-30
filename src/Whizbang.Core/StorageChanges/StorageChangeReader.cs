// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Publishes one storage change event (#3241). The default publishes it through the dispatcher. The save step calls it with
/// the outbox writes it makes held, so what it publishes through the dispatcher is stored by the save, not by the publish.
/// It must not run the service's own handlers: an event published to the outbox alone is handled from the inbox after the
/// save.
/// </summary>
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
/// <remarks>
/// It is published to the outbox alone (<see cref="Route.Outbox{T}(T)"/>), so none of the service's own handlers runs as it is
/// published: the save gives them the event through the service's inbox. A service with no outbox has no inbox either, and
/// its handlers run in process, as those of any event it publishes do.
/// </remarks>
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
    var system = dispatcher.AsSystem().ForAllTenants();
    var hasOutbox = scope.ServiceProvider.GetService<IWorkCoordinatorStrategy>() is not null;
    _ = await (hasOutbox ? system.PublishAsync(Route.Outbox(change)) : _publishInProcessAsync(system, change)).ConfigureAwait(false);
  }

  /// <summary>Publishes by the concrete type (no reflection), so routing and the event store see the real event.</summary>
  private static Task<IDeliveryReceipt> _publishInProcessAsync(DispatcherSecurityBuilder dispatcher, IStorageChangeEvent change) => change switch {
    StorageObjectCreated e => dispatcher.PublishAsync(e),
    StorageObjectContentUpdated e => dispatcher.PublishAsync(e),
    StorageObjectWritten e => dispatcher.PublishAsync(e),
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

/// <summary>What the save of one batch did (#3241), raised by the worker after every receive.</summary>
/// <param name="Source">The source's name.</param>
/// <param name="Read">How many changes the source returned.</param>
/// <param name="Dispatched">How many were dispatched as events.</param>
/// <param name="Duplicates">How many were already dispatched (a redelivery, or another caller dispatched them first) and were not dispatched again.</param>
/// <param name="Unwatched">How many no watch wanted.</param>
/// <param name="Cursor">The position after it; <see langword="null"/> for a source with none.</param>
/// <param name="PositionMoved">
/// Whether nothing was saved because another reader moved the source's position first; the batch is not acknowledged, and the
/// next read resumes from the position that reader saved.
/// </param>
/// <param name="Advanced">
/// Whether it saved a new position. A source with a position that returned no change and yet advanced may hold more after it.
/// </param>
/// <docs>fundamentals/storage/storage-change-events#monitoring</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeReaderTests.cs</tests>
public sealed record StorageChangePass(
  string Source, int Read, int Dispatched, int Duplicates, int Unwatched, string? Cursor, bool PositionMoved = false, bool Advanced = false);

/// <summary>
/// Reads one source, one batch per <see cref="ReadNextAsync"/> (#3241): from the saved position, through the
/// <see cref="StorageChangeSaveStep"/> that every trigger uses. Two readers of one source are harmless: the save lets one
/// of them move the position and the other starts again from there.
/// </summary>
/// <param name="source">The source.</param>
/// <param name="options">The watches and settings; the watches whose source this is are its.</param>
/// <param name="services">What it reads its position from and saves through.</param>
/// <param name="timeProvider">The clock; the system clock when <see langword="null"/>.</param>
/// <param name="sources">Every registered source, to tell which watches are this one's; just this source when <see langword="null"/>.</param>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeReaderTests.cs</tests>
public sealed class StorageChangeReader(
    IStorageChangeSource source, StorageChangeOptions options, StorageChangeSaveServices services,
    TimeProvider? timeProvider = null, IReadOnlyCollection<IStorageChangeSource>? sources = null) {
  // First: it refuses a missing argument, which the fields after it would only trip over.
  private readonly StorageChangeSaveStep _save = new(source, options, services, timeProvider, sources);
  private readonly IStorageChangeLedger _ledger = services.Ledger;
  private readonly int _batchSize = options.BatchSize;

  /// <summary>The source read.</summary>
  public IStorageChangeSource Source => _save.Source;

  /// <summary>Whether any watch reads this source; a reader with none is never run.</summary>
  public bool HasWatches => _save.HasWatches;

  /// <summary>Reads and dispatches the next batch.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the read did.</returns>
  public async Task<StorageChangePass> ReadNextAsync(CancellationToken cancellationToken) {
    var position = await _ledger.ReadCursorAsync(Source.Name, cancellationToken).ConfigureAwait(false);
    var batch = await Source.ReadAsync(position, _batchSize, cancellationToken).ConfigureAwait(false);
    return await _save.SaveAsync(batch, position, cancellationToken).ConfigureAwait(false);
  }
}
