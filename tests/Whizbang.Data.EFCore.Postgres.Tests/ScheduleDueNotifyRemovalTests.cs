// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// 1834 (#3409): <c>notify_schedules_due()</c> had no caller since the schedule due-poll source
/// (<c>PgScheduleDuePollSource</c>) took over raising the schedule doorbell, so the function is dropped. The reverse
/// script puts back the definition an earlier release shipped, and applying the migration again drops it again.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1834_TheUnusedScheduleDueNotifyIsDropped.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1834_TheUnusedScheduleDueNotifyIsDropped.down.sql</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class ScheduleDueNotifyRemovalTests : EFCoreTestBase {
  private const string MIGRATION = "1834_TheUnusedScheduleDueNotifyIsDropped";
  private const string COUNT_SQL = "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' AND p.proname = 'notify_schedules_due'";

  [Test]
  public async Task AMigratedDatabase_HasNoScheduleDueNotifyFunctionAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    await Assert.That(await _countAsync(conn)).IsEqualTo(0L)
      .Because("nothing calls notify_schedules_due(): the due-poll source raises the schedule doorbell");
  }

  [Test]
  public async Task TheReverseScript_PutsTheFunctionBack_AndAppliedAgainItIsDroppedAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    await _executeAsync(conn, _script($"MigrationReversals.{MIGRATION}.down.sql"));
    await Assert.That(await _countAsync(conn)).IsEqualTo(1L).Because("an earlier release's schema has the function");
    await using (var call = new NpgsqlCommand("SELECT public.notify_schedules_due()", conn)) {
      await Assert.That((int)(await call.ExecuteScalarAsync())!).IsEqualTo(0).Because("the restored function runs: no schedule is due");
    }

    await _executeAsync(conn, _script($"Migrations.{MIGRATION}.sql"));
    await Assert.That(await _countAsync(conn)).IsEqualTo(0L);
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn) {
    await using var command = new NpgsqlCommand(COUNT_SQL, conn);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  private static string _script(string resource) {
    using var stream = typeof(PostgresMigrationProvider).Assembly.GetManifestResourceStream("Whizbang.Data.Postgres." + resource)
      ?? throw new InvalidOperationException($"{resource} is embedded");
    using var reader = new StreamReader(stream);
    return MigrationConstants.Apply(reader.ReadToEnd().Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var command = new NpgsqlCommand(sql, conn);
    _ = await command.ExecuteNonQueryAsync();
  }
}
