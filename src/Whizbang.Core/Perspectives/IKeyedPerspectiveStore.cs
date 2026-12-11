// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;

namespace Whizbang.Core.Perspectives;

/// <summary>One row a keyed perspective's runner writes: its stream, its key, the model and what the row records.</summary>
/// <typeparam name="TModel">The row model.</typeparam>
/// <param name="StreamId">The stream the row belongs to.</param>
/// <param name="Key">The row's key parts.</param>
/// <param name="Model">The row, with its key fields set.</param>
/// <param name="Scope">The scope a new row is written with; an existing row keeps its own.</param>
/// <param name="Metadata">The last event that changed the row.</param>
/// <docs>fundamentals/perspectives/keyed-perspectives#stream-order</docs>
public sealed record KeyedRowWrite<TModel>(
    Guid StreamId,
    KeyedRowKey Key,
    TModel Model,
    PerspectiveScope Scope,
    PerspectiveMetadata Metadata) where TModel : class;

/// <summary>A stored row as the keyed runner reads it to apply an event: the row and the last event that changed it.</summary>
/// <typeparam name="TModel">The row model.</typeparam>
/// <param name="Model">The row.</param>
/// <param name="Metadata">The last event that changed the row, or null when the row records none.</param>
/// <docs>fundamentals/perspectives/keyed-perspectives#exactly-once</docs>
public sealed record KeyedStoredRow<TModel>(TModel Model, PerspectiveMetadata? Metadata) where TModel : class;

/// <summary>
/// The rows of a keyed perspective: one stream's many rows, each keyed by the stream plus its row-key parts. The keyed
/// runner writes through it; a reader looks rows up by stream or by full key, typed by the generated lookups.
/// </summary>
/// <typeparam name="TModel">The row model.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives#reading</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs</tests>
public interface IKeyedPerspectiveStore<TModel> where TModel : class {
  /// <summary>The row of <paramref name="streamId"/> keyed <paramref name="key"/>, or null when there is none.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="key">The row-key parts, in order.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The row, or null.</returns>
  Task<TModel?> GetAsync(Guid streamId, KeyedRowKey key, CancellationToken cancellationToken = default);

  /// <summary>
  /// The row of <paramref name="streamId"/> keyed <paramref name="key"/> with the last event that changed it, or null when
  /// there is none: what the runner reads before it applies a one-row event, so an event the row already reflects is not
  /// applied twice.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="key">The row-key parts, in order.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The row and its metadata, or null.</returns>
  Task<KeyedStoredRow<TModel>?> ReadForApplyAsync(Guid streamId, KeyedRowKey key, CancellationToken cancellationToken = default);

  /// <summary>Every row of <paramref name="streamId"/>, in key order.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows; empty when the stream has none.</returns>
  Task<IReadOnlyList<TModel>> ListAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Inserts the row, or updates it when its stream and key already have one, unless the stored row records a later
  /// event than the write's (the ordering guard ordinary rows are written with).
  /// </summary>
  /// <param name="row">The row.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the row is written.</returns>
  Task UpsertAsync(KeyedRowWrite<TModel> row, CancellationToken cancellationToken = default);

  /// <summary>
  /// Deletes every row of <paramref name="streamId"/>: the first step of rebuilding or rewinding the stream, whose
  /// replay then writes its rows again.
  /// </summary>
  /// <param name="streamId">The stream whose rows are deleted.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of rows deleted.</returns>
  Task<int> DeleteStreamAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Runs <paramref name="change"/> as one statement limited to <paramref name="streamId"/>, on the matching rows that do
  /// not already record <paramref name="metadata"/>'s event or a later one, so a batch replayed after a crash does not
  /// change a row twice.
  /// </summary>
  /// <param name="streamId">The stream whose rows the change reaches.</param>
  /// <param name="change">The update or delete.</param>
  /// <param name="metadata">The event that makes the change, which an updated row records.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of rows changed.</returns>
  Task<int> ApplyChangeAsync(
      Guid streamId, RowsChange<TModel> change, PerspectiveMetadata metadata, CancellationToken cancellationToken = default);

  /// <summary>
  /// Runs <paramref name="work"/> in one transaction, so a batch's reads see its own earlier writes and its writes land
  /// together; joins the caller's transaction when there is one. Before the work runs, the transaction holds the
  /// stream's partition at the epoch its work was claimed under and, for a perspective that never shows a stale order,
  /// its cursor at the generation the worker read, as an ordinary row write does; a write the fences refuse lands nowhere.
  /// </summary>
  /// <param name="streamId">The stream the batch writes.</param>
  /// <param name="work">The batch.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the batch is committed.</returns>
  Task RunInTransactionAsync(Guid streamId, Func<CancellationToken, Task> work, CancellationToken cancellationToken = default);
}
