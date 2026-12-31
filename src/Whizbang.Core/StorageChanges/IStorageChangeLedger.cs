// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// What one save of storage changes writes together (#3241): the messages the changes became, the provider ids of those
/// changes, and the source's new position.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs</tests>
public sealed record StorageChangeSave {
  /// <summary>The source's name.</summary>
  public required string Source { get; init; }

  /// <summary>The position the changes were read from; <see langword="null"/> when none was saved yet.</summary>
  public string? ReadPosition { get; init; }

  /// <summary>
  /// The position after the changes, saved only while <see cref="ReadPosition"/> is still the source's; <see langword="null"/>
  /// for a source with no position, whose changes are protected by their provider ids alone.
  /// </summary>
  public string? NextPosition { get; init; }

  /// <summary>The provider ids of the changes dispatched.</summary>
  public IReadOnlyCollection<string> ProviderEventIds { get; init; } = [];

  /// <summary>When they were dispatched, on the caller's clock: what the deduplication window is measured from.</summary>
  public required DateTimeOffset DispatchedAt { get; init; }

  /// <summary>The changes' events, as outbox messages.</summary>
  public IReadOnlyList<OutboxMessage> Messages { get; init; } = [];

  /// <summary>
  /// The events this service handles itself, as messages of its own inbox: saved with the rest, so an event is never saved
  /// without its handling.
  /// </summary>
  public IReadOnlyList<InboxMessage> InboxMessages { get; init; } = [];

  /// <summary>The partition count the messages are stored with.</summary>
  public int PartitionCount { get; init; }
}

/// <summary>What a save did (#3241).</summary>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs</tests>
public enum StorageChangeSaveOutcome {
  /// <summary>Everything was saved.</summary>
  Saved = 0,

  /// <summary>Nothing was saved: the source's position is no longer the one the changes were read from, so another reader saved first.</summary>
  PositionMoved = 1,

  /// <summary>
  /// Nothing was saved: some of the changes were already dispatched (<see cref="StorageChangeSaveResult.AlreadyDispatched"/>).
  /// Save again without them.
  /// </summary>
  AlreadyDispatched = 2,
}

/// <summary>What a save did, and which of its changes another caller had already dispatched (#3241).</summary>
/// <param name="Outcome">What it did.</param>
/// <param name="AlreadyDispatched">For <see cref="StorageChangeSaveOutcome.AlreadyDispatched"/>, the provider ids already dispatched, at least one; empty otherwise.</param>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs</tests>
public sealed record StorageChangeSaveResult(StorageChangeSaveOutcome Outcome, IReadOnlyCollection<string> AlreadyDispatched) {
  /// <summary>Everything was saved.</summary>
  public static readonly StorageChangeSaveResult Saved = new(StorageChangeSaveOutcome.Saved, []);

  /// <summary>Nothing was saved: another reader saved first.</summary>
  public static readonly StorageChangeSaveResult PositionMoved = new(StorageChangeSaveOutcome.PositionMoved, []);
}

/// <summary>
/// What is remembered of each storage change source (#3241): the position to resume from, and the provider ids of the
/// changes dispatched, so a restart resumes where it left and a change delivered again is not dispatched again. The only
/// way to record either is <see cref="SaveAsync"/>, which records them with the events they stand for: no caller can mark
/// a change dispatched without storing its event, or the reverse. The Postgres drivers keep them in the service's database
/// (<c>wh_storage_change_cursors</c> and <c>wh_storage_change_dispatched</c>); without a driver they are kept in process.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/InMemoryStorageChangeLedgerTests.cs</tests>
public interface IStorageChangeLedger {
  /// <summary>The position saved for <paramref name="source"/>, or <see langword="null"/> when none was.</summary>
  /// <param name="source">The source's name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The position.</returns>
  Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken);

  /// <summary>
  /// Which of <paramref name="providerEventIds"/> were dispatched from <paramref name="source"/> and are still remembered: a
  /// look ahead that spares handling a redelivery. <see cref="SaveAsync"/> is what decides.
  /// </summary>
  /// <param name="source">The source's name.</param>
  /// <param name="providerEventIds">The ids to look for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ids among them that were dispatched.</returns>
  Task<IReadOnlyCollection<string>> FindDispatchedAsync(string source, IReadOnlyCollection<string> providerEventIds, CancellationToken cancellationToken);

  /// <summary>
  /// Saves <paramref name="save"/> whole or not at all: its messages, its provider ids and its position. Of two callers
  /// saving one provider id at the same time, exactly one saves it.
  /// </summary>
  /// <param name="save">What to save.</param>
  /// <param name="storeMessages">
  /// Stores the save's messages, for a ledger with no transaction of its own to store them in. A ledger with a database
  /// stores <see cref="StorageChangeSave.Messages"/> and <see cref="StorageChangeSave.InboxMessages"/> in its transaction
  /// and never calls it.
  /// </param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it did.</returns>
  Task<StorageChangeSaveResult> SaveAsync(StorageChangeSave save, Func<CancellationToken, Task> storeMessages, CancellationToken cancellationToken);

  /// <summary>Forgets the changes of <paramref name="source"/> dispatched before <paramref name="before"/>.</summary>
  /// <param name="source">The source's name.</param>
  /// <param name="before">The cutoff.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many were forgotten.</returns>
  Task<int> ForgetDispatchedAsync(string source, DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>
/// The in-process <see cref="IStorageChangeLedger"/> (#3241), for a service without a database driver: best effort, for one
/// process's lifetime. Within the process, callers take turns, so a change two of them hold at once is dispatched once, and
/// a store that fails records nothing. It cannot span a crash or a second instance: a restart starts each source again from
/// its beginning and dispatches again what it finds, and a stop between storing the messages and recording them does the
/// same. Register a Postgres driver for the guarantee.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#without-a-database</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/InMemoryStorageChangeLedgerTests.cs</tests>
public sealed class InMemoryStorageChangeLedger : IStorageChangeLedger, IDisposable {
  private readonly SemaphoreSlim _turn = new(1, 1);
  private readonly Dictionary<string, string> _cursors = new(StringComparer.Ordinal);
  private readonly Dictionary<(string Source, string Id), DateTimeOffset> _dispatched = [];

  /// <inheritdoc />
  public Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken) =>
    _inTurnAsync(() => _cursors.GetValueOrDefault(source), cancellationToken);

  /// <inheritdoc />
  public Task<IReadOnlyCollection<string>> FindDispatchedAsync(
      string source, IReadOnlyCollection<string> providerEventIds, CancellationToken cancellationToken) =>
    _inTurnAsync(() => _alreadyDispatched(source, providerEventIds), cancellationToken);

  /// <inheritdoc />
  public async Task<StorageChangeSaveResult> SaveAsync(
      StorageChangeSave save, Func<CancellationToken, Task> storeMessages, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(save);
    ArgumentNullException.ThrowIfNull(storeMessages);
    await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      if (save.NextPosition is not null && !string.Equals(_cursors.GetValueOrDefault(save.Source), save.ReadPosition, StringComparison.Ordinal)) {
        return StorageChangeSaveResult.PositionMoved;
      }
      if (_alreadyDispatched(save.Source, save.ProviderEventIds) is { Count: > 0 } already) {
        return new StorageChangeSaveResult(StorageChangeSaveOutcome.AlreadyDispatched, already);
      }
      await storeMessages(cancellationToken).ConfigureAwait(false);
      foreach (var id in save.ProviderEventIds) {
        _dispatched[(save.Source, id)] = save.DispatchedAt;
      }
      if (save.NextPosition is { } next) {
        _cursors[save.Source] = next;
      }
      return StorageChangeSaveResult.Saved;
    } finally {
      _turn.Release();
    }
  }

  /// <inheritdoc />
  public Task<int> ForgetDispatchedAsync(string source, DateTimeOffset before, CancellationToken cancellationToken) =>
    _inTurnAsync(() => {
      var stale = _dispatched.Where(e => string.Equals(e.Key.Source, source, StringComparison.Ordinal) && e.Value < before)
        .Select(static e => e.Key).ToList();
      foreach (var key in stale) {
        _dispatched.Remove(key);
      }
      return stale.Count;
    }, cancellationToken);

  /// <inheritdoc />
  public void Dispose() => _turn.Dispose();

  private IReadOnlyCollection<string> _alreadyDispatched(string source, IReadOnlyCollection<string> providerEventIds) =>
    [.. providerEventIds.Where(id => _dispatched.ContainsKey((source, id))).Distinct(StringComparer.Ordinal)];

  // Runs one read or change of what is remembered while no save is in progress.
  private async Task<T> _inTurnAsync<T>(Func<T> body, CancellationToken cancellationToken) {
    await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      return body();
    } finally {
      _turn.Release();
    }
  }
}
