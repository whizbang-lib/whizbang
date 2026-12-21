// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// What the storage change reader remembers per source (#3241): the position to resume from, and the provider ids of the
/// changes it dispatched, so a restart resumes where it left and a change delivered again is not dispatched again. The
/// Postgres drivers keep it in the service's database (<c>wh_storage_change_cursors</c> and
/// <c>wh_storage_change_dispatched</c>); without a driver it is kept in process.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/InMemoryStorageChangeLedgerTests.cs</tests>
public interface IStorageChangeLedger {
  /// <summary>The position saved for <paramref name="source"/>, or <see langword="null"/> when none was.</summary>
  /// <param name="source">The source's name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The position.</returns>
  Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken);

  /// <summary>Saves <paramref name="cursor"/> as <paramref name="source"/>'s position, replacing the one saved.</summary>
  /// <param name="source">The source's name.</param>
  /// <param name="cursor">The position.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task SaveCursorAsync(string source, string cursor, CancellationToken cancellationToken);

  /// <summary>Which of <paramref name="providerEventIds"/> were dispatched from <paramref name="source"/> and are still remembered.</summary>
  /// <param name="source">The source's name.</param>
  /// <param name="providerEventIds">The ids to look for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ids among them that were dispatched.</returns>
  Task<IReadOnlyCollection<string>> FindDispatchedAsync(string source, IReadOnlyCollection<string> providerEventIds, CancellationToken cancellationToken);

  /// <summary>Records that the change <paramref name="providerEventId"/> of <paramref name="source"/> was dispatched.</summary>
  /// <param name="source">The source's name.</param>
  /// <param name="providerEventId">The change's provider id.</param>
  /// <param name="dispatchedAt">When.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task MarkDispatchedAsync(string source, string providerEventId, DateTimeOffset dispatchedAt, CancellationToken cancellationToken);

  /// <summary>Forgets the changes of <paramref name="source"/> dispatched before <paramref name="before"/>.</summary>
  /// <param name="source">The source's name.</param>
  /// <param name="before">The cutoff.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many were forgotten.</returns>
  Task<int> ForgetDispatchedAsync(string source, DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>
/// The in-process <see cref="IStorageChangeLedger"/> (#3241): what a service without a database driver remembers, for one
/// process's lifetime. A restart starts each source again from its beginning; register a Postgres driver to keep it.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/InMemoryStorageChangeLedgerTests.cs</tests>
public sealed class InMemoryStorageChangeLedger : IStorageChangeLedger {
  private readonly ConcurrentDictionary<string, string> _cursors = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<(string Source, string Id), DateTimeOffset> _dispatched = new();

  /// <inheritdoc />
  public Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken) =>
    Task.FromResult(_cursors.TryGetValue(source, out var cursor) ? cursor : null);

  /// <inheritdoc />
  public Task SaveCursorAsync(string source, string cursor, CancellationToken cancellationToken) {
    _cursors[source] = cursor;
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<IReadOnlyCollection<string>> FindDispatchedAsync(
      string source, IReadOnlyCollection<string> providerEventIds, CancellationToken cancellationToken) =>
    Task.FromResult<IReadOnlyCollection<string>>([.. providerEventIds.Where(id => _dispatched.ContainsKey((source, id))).Distinct(StringComparer.Ordinal)]);

  /// <inheritdoc />
  public Task MarkDispatchedAsync(string source, string providerEventId, DateTimeOffset dispatchedAt, CancellationToken cancellationToken) {
    _dispatched[(source, providerEventId)] = dispatchedAt;
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<int> ForgetDispatchedAsync(string source, DateTimeOffset before, CancellationToken cancellationToken) {
    var stale = _dispatched.Where(e => string.Equals(e.Key.Source, source, StringComparison.Ordinal) && e.Value < before)
      .Select(static e => e.Key).ToList();
    foreach (var key in stale) {
      _dispatched.TryRemove(key, out _);
    }
    return Task.FromResult(stale.Count);
  }
}
