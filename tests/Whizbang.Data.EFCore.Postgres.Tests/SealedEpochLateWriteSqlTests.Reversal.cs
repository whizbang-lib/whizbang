// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3219: reversing the migrations that keep the sealed-epoch refold queue loses no pending refold. 1480's reverse drops the
/// queue and cannot be changed, so the reverse of every later migration that keeps the queue runs first, in the one
/// transaction a schema rollback uses, and must leave every queued epoch refolded and the origin generation moved for a
/// local one before 1480's reverse drops what is left.
/// </summary>
/// <docs>operations/infrastructure/migrations#how-a-migration-is-reversed</docs>
public partial class SealedEpochLateWriteSqlTests {
  private const string REFOLD_QUEUE = "wh_sealed_epoch_refold_queue";

  [GeneratedRegex(@"^(\d+)_")]
  private static partial Regex _migrationNumber();

  [Test]
  public async Task ReversingTheRefoldQueuesMigrations_RefoldsEveryQueuedEpoch_BeforeTheQueueIsDroppedAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);
    var generationBefore = await _generationAsync(conn);
    await _whileTheEpochIsLockedAsync(_zero, 0, () => _insertAsync(conn, null, originSequence: null, commitSequence: 5, settled: true));
    await _whileTheEpochIsLockedAsync(origin, 1, () => _insertAsync(conn, origin, originSequence: 17, commitSequence: null, settled: true));
    await Assert.That(await _queuedEpochsAsync(conn)).IsEqualTo(2L).Because("setup: both commits deferred their refolds");
    await Assert.That(await _foldIsFreshAsync(conn, _zero, 0)).IsFalse();
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsFalse();

    var reversed = _reversesOfTheQueuesMigrations();
    await using (var tx = await conn.BeginTransactionAsync()) {
      foreach (var (_, sql) in reversed) {
        await _execAsync(conn, sql);
      }
      await tx.CommitAsync();
    }

    await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM pg_class WHERE relname = '{REFOLD_QUEUE}'")).IsEqualTo(0L)
      .Because("setup: the reverses ran down to 1480, which drops the queue");
    await Assert.That(await _foldIsFreshAsync(conn, _zero, 0)).IsTrue()
      .Because("the local epoch's queued refold ran before the queue was dropped");
    await Assert.That(await _storedCountAsync(conn, _zero, 0)).IsEqualTo(3L);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
    await Assert.That(await _generationAsync(conn)).IsGreaterThan(generationBefore)
      .Because("a rewritten local sealed epoch moves the generation, or this service's consumers never lower their seals");
    await Assert.That(reversed.Max(r => r.Number)).IsGreaterThan(1480)
      .Because("1480's own reverse drops the queue; a later reverse must drain it first");
  }

  /// <summary>The reverse of every migration from 1480 on whose forward script keeps the refold queue, newest first, as a
  /// schema rollback runs them.</summary>
  private static (int Number, string Sql)[] _reversesOfTheQueuesMigrations() {
    var assembly = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly;
    const string reversals = "Whizbang.Data.Postgres.MigrationReversals.";
    return [.. assembly.GetManifestResourceNames()
      .Where(n => n.StartsWith(reversals, StringComparison.Ordinal) && n.EndsWith(".down.sql", StringComparison.Ordinal))
      .Select(n => n[reversals.Length..^".down.sql".Length])
      .OrderDescending(Whizbang.Data.Postgres.MigrationFileOrder.Instance)
      .Select(name => (Name: name, Number: int.Parse(_migrationNumber().Match(name).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)))
      .Where(m => m.Number >= 1480 && _resource($"Migrations.{m.Name}.sql").Contains(REFOLD_QUEUE, StringComparison.Ordinal))
      .Select(m => (m.Number, _resource($"MigrationReversals.{m.Name}.down.sql")))];
  }

  private static string _resource(string name) {
    using var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres." + name) ?? throw new InvalidOperationException($"{name} is embedded");
    using var reader = new StreamReader(stream);
    return Whizbang.Data.Postgres.MigrationConstants.Apply(reader.ReadToEnd().Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }
}
