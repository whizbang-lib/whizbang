// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.StorageChanges;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3241: the storage change ledger in the service's database (migration 1600): each source's position is saved and
/// replaced, the dispatched provider ids are found per source, and the ones dispatched before a cutoff are forgotten, so a
/// restart or a takeover resumes where the last reader left and dispatches nothing twice.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
[Category("Shard2")]
public class StorageChangeLedgerSqlTests : EFCoreTestBase {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

  private PgStorageChangeLedger _ledger() => new(
    Options.Create(new WhizbangNotificationOptions()),
    new ConfigurationBuilder().Build(),
    new DriverConnectionStringFallback(ConnectionString));

  [Test]
  public async Task Cursor_IsSavedPerSource_AndReplacedAsync(CancellationToken cancellationToken) {
    var ledger = _ledger();

    var before = await ledger.ReadCursorAsync("a", cancellationToken);
    await ledger.SaveCursorAsync("a", "1", cancellationToken);
    await ledger.SaveCursorAsync("a", "2", cancellationToken);
    await ledger.SaveCursorAsync("b", "9", cancellationToken);

    await Assert.That(before).IsNull();
    await Assert.That(await ledger.ReadCursorAsync("a", cancellationToken)).IsEqualTo("2");
    await Assert.That(await _ledger().ReadCursorAsync("b", cancellationToken)).IsEqualTo("9")
      .Because("another instance reads the position this one saved");
  }

  [Test]
  public async Task Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync(CancellationToken cancellationToken) {
    var ledger = _ledger();
    await ledger.MarkDispatchedAsync("a", "e1", _t0, cancellationToken);
    await ledger.MarkDispatchedAsync("a", "e2", _t0.AddDays(2), cancellationToken);
    await ledger.MarkDispatchedAsync("b", "e1", _t0, cancellationToken);
    await ledger.MarkDispatchedAsync("a", "e1", _t0, cancellationToken);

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
