// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Lens reads of framework-owned soft delete (#3063): a lens reads live records by default, an explicit option includes
/// deleted records or reads only them, and a deleted life is read by its stream and deleting event.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
[Category("Integration")]
[Category("Shard3")]
public class SoftDeleteLensTests {
  private static readonly Guid _live = PerspectiveLives.LiveKey;

  private sealed record Fixture(LivesDatabase Db, Guid Stream, Guid Deleted, Guid DeletedOnly, Guid DeletedOnlyKey);

  // One stream with a live record and a deleted one, and one stream with a deleted record only.
  private static async Task<Fixture> _fixtureAsync(string label) {
    var db = await LivesDatabase.CreateAsync(label);
    var stream = Guid.CreateVersion7();
    var deleted = Guid.CreateVersion7();
    var deletedOnly = Guid.CreateVersion7();
    var deletedOnlyKey = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, deleted, DateTimeOffset.UnixEpoch, "first-life");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "second-life");
    await SoftDeleteStoreSqlTests._insertAsync(db, deletedOnly, deletedOnlyKey, DateTimeOffset.UnixEpoch, "gone");
    return new Fixture(db, stream, deleted, deletedOnly, deletedOnlyKey);
  }

  [Test]
  public async Task ByDefault_ALensReadsLiveRecordsOnlyAsync() {
    var f = await _fixtureAsync("lens_default");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var rows = await lens.DefaultScope.Query.ToListAsync();
    var byId = await lens.DefaultScope.GetByIdAsync(f.Stream);
    var deletedStream = await lens.DefaultScope.GetByIdAsync(f.DeletedOnly);

    List<string> expected = ["second-life"];
    await Assert.That(rows.ConvertAll(r => r.Data.Name)).IsEquivalentTo(expected);
    await Assert.That(rows.Single().IsDeleted).IsFalse();
    await Assert.That(byId!.Name).IsEqualTo("second-life");
    await Assert.That(deletedStream).IsNull().Because("a read by id reads the live record, and that stream has none");
  }

  [Test]
  public async Task IncludeDeleted_ReadsLiveAndDeletedRecordsAsync() {
    var f = await _fixtureAsync("lens_include");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var rows = await lens.DefaultScope.IncludeDeleted().Query.ToListAsync();
    var byId = await lens.DefaultScope.IncludeDeleted().GetByIdAsync(f.Stream);

    List<(Guid, Guid?, string)> expected = [(f.Stream, null, "second-life"),
        (f.Stream, f.Deleted, "first-life"),
        (f.DeletedOnly, f.DeletedOnlyKey, "gone"),];
    await Assert.That(rows.ConvertAll(r => (r.Id, r.DeletedId, r.Data.Name))).IsEquivalentTo(
      expected);
    await Assert.That(rows.Single(r => r.DeletedId == f.Deleted).DeletedAt).IsEqualTo(DateTimeOffset.UnixEpoch);
    await Assert.That(rows.Count(r => r.IsDeleted)).IsEqualTo(2);
    await Assert.That(byId!.Name).IsEqualTo("second-life").Because("a read by id reads the live record, deleted ones included or not");
  }

  [Test]
  public async Task OnlyDeleted_ReadsDeletedRecordsOnlyAsync() {
    var f = await _fixtureAsync("lens_only");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var rows = await lens.DefaultScope.OnlyDeleted().Query.ToListAsync();
    var byId = await lens.DefaultScope.OnlyDeleted().GetByIdAsync(f.DeletedOnly);

    List<string> expected = ["first-life", "gone"];
    await Assert.That(rows.ConvertAll(r => r.Data.Name)).IsEquivalentTo(expected);
    await Assert.That(rows.All(r => r.IsDeleted)).IsTrue();
    await Assert.That(byId!.Name).IsEqualTo("gone").Because("a read by id of deleted records reads the most recently deleted one");
  }

  [Test]
  public async Task GetByIdAsync_WithADeletedId_ReadsThatLifeAsync() {
    var f = await _fixtureAsync("lens_life");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var life = await lens.DefaultScope.GetByIdAsync(f.Stream, f.Deleted);
    var missing = await lens.DefaultScope.GetByIdAsync(f.Stream, Guid.CreateVersion7());

    await Assert.That(life!.Name).IsEqualTo("first-life");
    await Assert.That(missing).IsNull();
  }
}
