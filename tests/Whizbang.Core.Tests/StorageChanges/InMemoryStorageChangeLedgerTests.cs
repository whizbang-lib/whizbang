// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: the in-process ledger saves a position, dispatched ids and their messages together or not at all, within one
/// process: a position that moved, or an id already dispatched, saves nothing, and a store that fails records nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/IStorageChangeLedger.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#without-a-database</docs>
public class InMemoryStorageChangeLedgerTests {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Position_IsSavedPerSource_AndOnlyFromTheOneReadAsync() {
    using var ledger = new InMemoryStorageChangeLedger();

    var before = await ledger.ReadCursorAsync("a", default);
    var first = await ledger.SaveAsync("a", read: null, next: "1", _t0);
    var stale = await ledger.SaveAsync("a", read: null, next: "1b", _t0, "late");
    var second = await ledger.SaveAsync("a", read: "1", next: "2", _t0);
    var other = await ledger.SaveAsync("b", read: null, next: "9", _t0);

    await Assert.That(before).IsNull();
    await Assert.That(new[] { first, second, other }.All(r => r.Outcome == StorageChangeSaveOutcome.Saved)).IsTrue();
    await Assert.That(stale.Outcome).IsEqualTo(StorageChangeSaveOutcome.PositionMoved);
    await Assert.That((await ledger.FindDispatchedAsync("a", ["late"], default)).Count).IsEqualTo(0).Because("nothing of a refused save is kept");
    await Assert.That(await ledger.ReadCursorAsync("a", default)).IsEqualTo("2");
    await Assert.That(await ledger.ReadCursorAsync("b", default)).IsEqualTo("9");
  }

  [Test]
  public async Task Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync() {
    using var ledger = new InMemoryStorageChangeLedger();
    await ledger.SaveAsync("a", read: null, next: null, _t0, "e1");
    await ledger.SaveAsync("a", read: null, next: null, _t0.AddDays(2), "e2");
    await ledger.SaveAsync("b", read: null, next: null, _t0, "e1");

    var found = await ledger.FindDispatchedAsync("a", ["e1", "e2", "e3"], default);
    var forgotten = await ledger.ForgetDispatchedAsync("a", _t0.AddDays(1), default);
    var after = await ledger.FindDispatchedAsync("a", ["e1", "e2"], default);

    await Assert.That(found).IsEquivalentTo(["e1", "e2"]);
    await Assert.That(forgotten).IsEqualTo(1);
    await Assert.That(after).IsEquivalentTo(["e2"]);
    await Assert.That(await ledger.FindDispatchedAsync("b", ["e1"], default)).IsEquivalentTo(["e1"])
      .Because("another source's ids are its own");
  }

  [Test]
  public async Task ASaveOfAnIdAlreadyDispatched_NamesIt_AndSavesNothingAsync() {
    using var ledger = new InMemoryStorageChangeLedger();
    await ledger.SaveAsync("a", read: null, next: "1", _t0, "e1");
    var stored = false;

    var result = await ledger.SaveAsync(
      new StorageChangeSave { Source = "a", ReadPosition = "1", NextPosition = "2", ProviderEventIds = ["e1", "e2"], DispatchedAt = _t0 },
      _ => {
        stored = true;
        return Task.CompletedTask;
      }, default);

    await Assert.That(result.Outcome).IsEqualTo(StorageChangeSaveOutcome.AlreadyDispatched);
    await Assert.That(result.AlreadyDispatched).IsEquivalentTo(["e1"]);
    await Assert.That(stored).IsFalse();
    await Assert.That(await ledger.ReadCursorAsync("a", default)).IsEqualTo("1");
    await Assert.That((await ledger.FindDispatchedAsync("a", ["e2"], default)).Count).IsEqualTo(0);
  }

  [Test]
  public async Task AStoreThatFails_RecordsNothing_AndTheNextSaveSucceedsAsync() {
    using var ledger = new InMemoryStorageChangeLedger();
    var save = new StorageChangeSave { Source = "a", NextPosition = "1", ProviderEventIds = ["e1"], DispatchedAt = _t0 };

    await Assert.That(async () => await ledger.SaveAsync(save, _ => throw new InvalidOperationException("the store failed"), default))
      .Throws<InvalidOperationException>();
    var position = await ledger.ReadCursorAsync("a", default);
    var retry = await ledger.SaveAsync(save, _ => Task.CompletedTask, default);

    await Assert.That(position).IsNull();
    await Assert.That(retry.Outcome).IsEqualTo(StorageChangeSaveOutcome.Saved);
  }

  [Test]
  public async Task TwoSavesOfOneId_AtTheSameTime_SaveItOnceAsync() {
    using var ledger = new InMemoryStorageChangeLedger();
    var save = new StorageChangeSave { Source = "a", ProviderEventIds = ["e1"], DispatchedAt = _t0 };
    var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var first = ledger.SaveAsync(save, _ => {
      storing.SetResult();
      return finish.Task;
    }, default);
    await storing.Task;
    var second = ledger.SaveAsync(save, _ => throw new InvalidOperationException("stored twice"), default);
    finish.SetResult();

    await Assert.That((await first).Outcome).IsEqualTo(StorageChangeSaveOutcome.Saved);
    await Assert.That((await second).Outcome).IsEqualTo(StorageChangeSaveOutcome.AlreadyDispatched);
  }

  [Test]
  public async Task Save_RefusesAMissingPartAsync() {
    using var ledger = new InMemoryStorageChangeLedger();

    await Assert.That(async () => await ledger.SaveAsync(null!, _ => Task.CompletedTask, default)).Throws<ArgumentNullException>();
    await Assert.That(async () => await ledger.SaveAsync(new StorageChangeSave { Source = "a", DispatchedAt = _t0 }, null!, default))
      .Throws<ArgumentNullException>();
  }
}

/// <summary>Saves with no messages, for a test that seeds or checks positions and ids alone.</summary>
internal static class StorageChangeLedgerTestExtensions {
  public static Task<StorageChangeSaveResult> SaveAsync(
      this IStorageChangeLedger ledger, string source, string? read, string? next, DateTimeOffset at, params string[] ids) =>
    ledger.SaveAsync(new StorageChangeSave { Source = source, ReadPosition = read, NextPosition = next, ProviderEventIds = ids, DispatchedAt = at },
      static _ => Task.CompletedTask, CancellationToken.None);
}
