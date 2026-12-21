// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: the in-process ledger keeps each source's position and dispatched ids apart, answers which ids were dispatched,
/// and forgets the ones dispatched before a cutoff.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/IStorageChangeLedger.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
public class InMemoryStorageChangeLedgerTests {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Cursor_IsSavedPerSource_AndReplacedAsync() {
    var ledger = new InMemoryStorageChangeLedger();

    var before = await ledger.ReadCursorAsync("a", default);
    await ledger.SaveCursorAsync("a", "1", default);
    await ledger.SaveCursorAsync("a", "2", default);
    await ledger.SaveCursorAsync("b", "9", default);

    await Assert.That(before).IsNull();
    await Assert.That(await ledger.ReadCursorAsync("a", default)).IsEqualTo("2");
    await Assert.That(await ledger.ReadCursorAsync("b", default)).IsEqualTo("9");
  }

  [Test]
  public async Task Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync() {
    var ledger = new InMemoryStorageChangeLedger();
    await ledger.MarkDispatchedAsync("a", "e1", _t0, default);
    await ledger.MarkDispatchedAsync("a", "e2", _t0.AddDays(2), default);
    await ledger.MarkDispatchedAsync("b", "e1", _t0, default);
    await ledger.MarkDispatchedAsync("a", "e1", _t0, default);

    var found = await ledger.FindDispatchedAsync("a", ["e1", "e2", "e3"], default);
    var forgotten = await ledger.ForgetDispatchedAsync("a", _t0.AddDays(1), default);
    var after = await ledger.FindDispatchedAsync("a", ["e1", "e2"], default);

    await Assert.That(found).IsEquivalentTo(["e1", "e2"]);
    await Assert.That(forgotten).IsEqualTo(1);
    await Assert.That(after).IsEquivalentTo(["e2"]);
    await Assert.That(await ledger.FindDispatchedAsync("b", ["e1"], default)).IsEquivalentTo(["e1"])
      .Because("another source's ids are its own");
  }
}
