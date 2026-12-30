// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.StorageChanges;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.StorageChanges;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3241: the storage change ledger in the service's database (migration 1600): a save moves a source's position only from
/// the one it was read from, and records provider ids only when none of them was dispatched; anything else saves nothing.
/// Ids are found per source, and the ones dispatched before a cutoff are forgotten.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
[Category("Shard2")]
public class StorageChangeLedgerSqlTests : EFCoreTestBase {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

  private PgStorageChangeLedger _ledger() => new(
    Options.Create(new WhizbangNotificationOptions()),
    new ConfigurationBuilder().Build(),
    new DriverConnectionStringFallback(ConnectionString));

  private static StorageChangeSave _save(string source, string? read, string? next, DateTimeOffset at, params string[] ids) =>
    new() { Source = source, ReadPosition = read, NextPosition = next, ProviderEventIds = ids, DispatchedAt = at, PartitionCount = 4 };

  // The ledger stores a save's messages itself, so it never asks its caller to.
  private static Task _neverAsked(CancellationToken cancellationToken) => throw new InvalidOperationException("the ledger has a database");

  [Test]
  public async Task Position_IsSavedPerSource_AndOnlyFromTheOneReadAsync(CancellationToken cancellationToken) {
    var ledger = _ledger();

    var before = await ledger.ReadCursorAsync("a", cancellationToken);
    var first = await ledger.SaveAsync(_save("a", null, "1", _t0), _neverAsked, cancellationToken);
    var staleStart = await ledger.SaveAsync(_save("a", null, "1b", _t0, "late"), _neverAsked, cancellationToken);
    var second = await ledger.SaveAsync(_save("a", "1", "2", _t0), _neverAsked, cancellationToken);
    var stale = await ledger.SaveAsync(_save("a", "1", "2b", _t0, "late"), _neverAsked, cancellationToken);
    var other = await ledger.SaveAsync(_save("b", null, "9", _t0), _neverAsked, cancellationToken);

    await Assert.That(before).IsNull();
    await Assert.That(new[] { first, second, other }.Select(r => r.Outcome)).IsEquivalentTo(
      [StorageChangeSaveOutcome.Saved, StorageChangeSaveOutcome.Saved, StorageChangeSaveOutcome.Saved]);
    await Assert.That(staleStart.Outcome).IsEqualTo(StorageChangeSaveOutcome.PositionMoved).Because("a first position was saved meanwhile");
    await Assert.That(stale.Outcome).IsEqualTo(StorageChangeSaveOutcome.PositionMoved).Because("the position moved since it was read");
    await Assert.That((await ledger.FindDispatchedAsync("a", ["late"], cancellationToken)).Count).IsEqualTo(0)
      .Because("nothing of a refused save is kept");
    await Assert.That(await ledger.ReadCursorAsync("a", cancellationToken)).IsEqualTo("2");
    await Assert.That(await _ledger().ReadCursorAsync("b", cancellationToken)).IsEqualTo("9")
      .Because("another instance reads the position this one saved");
  }

  [Test]
  public async Task ASaveOfAnIdAlreadyDispatched_NamesIt_AndSavesNothingAsync(CancellationToken cancellationToken) {
    var ledger = _ledger();
    await ledger.SaveAsync(_save("a", null, "1", _t0, "e1", "e3"), _neverAsked, cancellationToken);

    var result = await ledger.SaveAsync(_save("a", "1", "2", _t0, "e3", "e2", "e1"), _neverAsked, cancellationToken);

    await Assert.That(result.Outcome).IsEqualTo(StorageChangeSaveOutcome.AlreadyDispatched);
    await Assert.That(result.AlreadyDispatched).IsEquivalentTo(["e1", "e3"]);
    await Assert.That(await ledger.ReadCursorAsync("a", cancellationToken)).IsEqualTo("1").Because("nothing of it is kept, the position included");
    await Assert.That((await ledger.FindDispatchedAsync("a", ["e2"], cancellationToken)).Count).IsEqualTo(0);
    await Assert.That(async () => await ledger.SaveAsync(null!, _neverAsked, cancellationToken)).Throws<ArgumentNullException>();
  }

  [Test]
  [Arguments(true, StorageChangeSaveOutcome.AlreadyDispatched)]
  [Arguments(false, StorageChangeSaveOutcome.Saved)]
  public async Task ASaveOfAnIdAnotherIsSaving_WaitsForIt_AndTakesTheIdOnlyWhenThatOneIsUndoneAsync(
      bool commits, StorageChangeSaveOutcome expected, CancellationToken cancellationToken) {
    await using var other = new NpgsqlConnection(ConnectionString);
    await other.OpenAsync(cancellationToken);
    await using var saving = await other.BeginTransactionAsync(cancellationToken);
    await using (var cmd = new NpgsqlCommand(
        "SELECT outcome FROM wh_save_storage_changes('a', NULL, NULL, ARRAY['e1'], now(), '[]'::jsonb, '[]'::jsonb, now(), 4)", other, saving)) {
      await Assert.That((string)(await cmd.ExecuteScalarAsync(cancellationToken))!).IsEqualTo("saved");
    }

    var waiting = _ledger().SaveAsync(_save("a", null, null, _t0, "e1"), _neverAsked, cancellationToken);
    await _untilABackendWaitsForAsync(other.ProcessID, cancellationToken);
    await (commits ? saving.CommitAsync(cancellationToken) : saving.RollbackAsync(cancellationToken));

    await Assert.That((await waiting).Outcome).IsEqualTo(expected);
    await Assert.That(await _ledger().FindDispatchedAsync("a", ["e1"], cancellationToken)).IsEquivalentTo(["e1"])
      .Because("one of the two saved it, and only one");
  }

  // The signal is the server's own pg_blocking_pids; the token only bounds a wait that never comes.
  private async Task _untilABackendWaitsForAsync(int holder, CancellationToken cancellationToken) {
    await using var observer = new NpgsqlConnection(ConnectionString);
    await observer.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity a WHERE @holder = ANY(pg_blocking_pids(a.pid)))", observer);
    cmd.Parameters.AddWithValue(nameof(holder), holder);
    while (!(bool)(await cmd.ExecuteScalarAsync(cancellationToken))!) {
      await Task.Yield();
    }
  }

  [Test]
  public async Task Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync(CancellationToken cancellationToken) {
    var ledger = _ledger();
    await ledger.SaveAsync(_save("a", null, null, _t0, "e1"), _neverAsked, cancellationToken);
    await ledger.SaveAsync(_save("a", null, null, _t0.AddDays(2), "e2"), _neverAsked, cancellationToken);
    await ledger.SaveAsync(_save("b", null, null, _t0, "e1"), _neverAsked, cancellationToken);

    var found = await ledger.FindDispatchedAsync("a", ["e1", "e2", "e3"], cancellationToken);
    var forgotten = await ledger.ForgetDispatchedAsync("a", _t0.AddDays(1), cancellationToken);
    var after = await ledger.FindDispatchedAsync("a", ["e1", "e2"], cancellationToken);
    var none = await ledger.FindDispatchedAsync("a", [], cancellationToken);

    await Assert.That(found).IsEquivalentTo(["e1", "e2"]);
    await Assert.That(forgotten).IsEqualTo(1);
    await Assert.That(after).IsEquivalentTo(["e2"]);
    await Assert.That(none.Count).IsEqualTo(0);
    await Assert.That(await ledger.FindDispatchedAsync("b", ["e1"], cancellationToken)).IsEquivalentTo(["e1"])
      .Because("another source's ids are its own");
  }

  [Test]
  public async Task TheLedger_WithNoConnection_SaysSoAsync(CancellationToken cancellationToken) {
    var ledger = new PgStorageChangeLedger(Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build());

    await Assert.That(async () => await ledger.ReadCursorAsync("a", cancellationToken)).Throws<InvalidOperationException>()
      .WithMessageMatching("*storage change*");
    await Assert.That(() => new PgStorageChangeLedger(null!, new ConfigurationBuilder().Build())).Throws<ArgumentNullException>();
    await Assert.That(() => new PgStorageChangeLedger(Options.Create(new WhizbangNotificationOptions()), null!)).Throws<ArgumentNullException>();
  }
}
