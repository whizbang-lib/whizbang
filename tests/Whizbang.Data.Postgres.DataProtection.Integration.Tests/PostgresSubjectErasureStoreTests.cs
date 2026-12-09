// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// The erasure store's edges on a real database (#2980): an empty question, a claim that cannot be taken, a tombstone of
/// an erasure whose selector named no subjects, and a claim disposed without completing.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class PostgresSubjectErasureStoreTests {
  [Test]
  [Timeout(180_000)]
  public async Task Edges_AnEmptyQuestion_AnUnclaimableCursor_AndAnOpenAxisTombstoneAsync(CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var clock = new FixedClock(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
    var store = new PostgresSubjectErasureStore(_opener(databases.ConnectionString), "public", clock);
    var missing = new PostgresSubjectErasureStore(_opener(databases.ConnectionString), "no_such_schema");
    var erasure = new SubjectErasure(3, new SubjectKeySelector { Classes = [DataClass.Health], Purposes = [null, "Care"] },
      [new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)], new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero));

    var none = await store.FindStreamsAsync([], cancellationToken);
    await Assert.That(async () => await missing.TryClaimAsync(cancellationToken)).Throws<PostgresException>();
    await using (var abandoned = await store.TryClaimAsync(cancellationToken)) {
      await Assert.That(abandoned!.Cursor).IsEqualTo(0L);
    }
    var claim = await store.TryClaimAsync(cancellationToken);
    await using (claim) {
      await claim!.CompleteAsync(erasure, new SubjectErasureOutcome(0, 0, 0, 0, 0, 0), cancellationToken);
    }
    var cursor = await store.GetCursorAsync(cancellationToken);
    var tombstone = await databases.TextOfAsync("wh_subject_erasure_tombstones", cancellationToken);

    await Assert.That(none).IsEmpty();
    await Assert.That(cursor).IsEqualTo(3L).Because("a claim disposed without completing changed nothing; the completed one moved it");
    await Assert.That(tombstone).Contains("\"selector_subject_count\":null").And.Contains("\"subjects_removed\":1");
    await using (var connection = await _opener(databases.ConnectionString)(cancellationToken)) {
      await using var dated = new NpgsqlCommand(
        "SELECT erased_at = '2026-12-09T09:00:00Z' AND cascaded_at = '2026-12-09T10:00:00Z' FROM wh_subject_erasure_tombstones", connection);
      await Assert.That((bool)(await dated.ExecuteScalarAsync(cancellationToken))!).IsTrue()
        .Because("the tombstone is dated by the erasure and by the service's clock");
    }
    await Assert.That(() => new PostgresSubjectErasureStore(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new PerspectiveSubjectIdsStartupStep(null!, null)).Throws<ArgumentNullException>();
    await Assert.That(new PerspectiveSubjectIdsStartupStep(_opener(databases.ConnectionString), null).Descriptor.DependsOn)
      .IsEquivalentTo([Whizbang.Core.Startup.FrameworkStartupSteps.MIGRATE]).Because("the trigger's function is a migration's");
    await Assert.That(async () => await store.FindStreamsAsync(null!, cancellationToken)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.ClearIndexHashesAsync("t", null!, [], cancellationToken)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.RowsAmongAsync("not a table", [], null, cancellationToken)).Throws<ArgumentException>();
  }

  private static Func<CancellationToken, ValueTask<NpgsqlConnection>> _opener(string connectionString) => async ct => {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    return connection;
  };

  /// <summary>A clock that always reads the same instant.</summary>
  private sealed class FixedClock(DateTimeOffset now) : TimeProvider {
    public override DateTimeOffset GetUtcNow() => now;
  }
}
