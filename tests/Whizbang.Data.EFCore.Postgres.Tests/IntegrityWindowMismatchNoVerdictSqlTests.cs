// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What the coordinator reads when a window-mismatch explanation (<c>wh_integrity_window_mismatch_is_recorded_loss</c>,
/// #3052, and <c>wh_integrity_window_mismatch_is_uncomparable</c>, #3010) answers with no verdict at all.
/// </summary>
/// <remarks>
/// <para>
/// The shipped functions always answer true or false, so this is defensive. It is pinned because the safe reading of no
/// verdict is "not explained": the window is then drilled down as before. Reading it as explained would leave a window's
/// mismatch unexamined on nothing, and a cast of the answer would throw on it instead.
/// </para>
/// <para>
/// The setup REPLACES the functions, so this lives in a class of its own: <c>EFCoreTestBase</c> gives each test a database
/// of its own, and no other test reads the crippled functions.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
[Category("Integration")]
[Category("Shard2")]
public class IntegrityWindowMismatchNoVerdictSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.NoVerdictProbe, Contracts";

  private static async Task _answerNoVerdictAsync(WorkCoordinationDbContext ctx, string function) {
    var connection = (NpgsqlConnection)ctx.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open) {
      await connection.OpenAsync();
    }
    await using var replace = connection.CreateCommand();
#pragma warning disable S2077 // The function name is one of this class's constants.
    replace.CommandText = $"""
      CREATE OR REPLACE FUNCTION {function}(
        p_origin_service_id UUID, p_tenant_scope TEXT, p_event_type TEXT, p_since BIGINT, p_until BIGINT,
        p_difference_lo BIGINT, p_difference_hi BIGINT, p_difference_count BIGINT)
      RETURNS BOOLEAN LANGUAGE sql AS 'SELECT NULL::boolean';
      """;
#pragma warning restore S2077
    _ = await replace.ExecuteNonQueryAsync();
  }

  [Test]
  public async Task RecordedLoss_AnAnswerWithNoVerdict_IsNotARecordedLossAsync() {
    await using var ctx = CreateDbContext();
    await _answerNoVerdictAsync(ctx, "wh_integrity_window_mismatch_is_recorded_loss");
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var explained = await coordinator.IntegrityWindowMismatchIsRecordedLossAsync(
      TrackedGuid.New().Value, null, TYPE, 100, 200, 1, 2, 3);

    await Assert.That(explained).IsFalse()
      .Because("no verdict explains nothing: the window is drilled down as before");
  }

  [Test]
  public async Task Uncomparable_AnAnswerWithNoVerdict_IsNotUncomparableAsync() {
    await using var ctx = CreateDbContext();
    await _answerNoVerdictAsync(ctx, "wh_integrity_window_mismatch_is_uncomparable");
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var explained = await coordinator.IntegrityWindowMismatchIsUncomparableAsync(
      TrackedGuid.New().Value, "tenant-a", TYPE, 100, 200, 1, 2, 3);

    await Assert.That(explained).IsFalse()
      .Because("no verdict explains nothing: the window is drilled down as before");
  }
}
