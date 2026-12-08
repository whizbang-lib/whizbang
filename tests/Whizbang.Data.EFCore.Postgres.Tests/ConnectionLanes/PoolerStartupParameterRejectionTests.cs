// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// Hotfix: a transaction-mode pooler that neither ignores nor tracks a startup parameter (Azure's built-in PgBouncer and
/// <c>search_path</c>) refuses the connection with FATAL 08P01 "unsupported startup parameter". That refusal, and only
/// that one, is explained with the remedy; the explanation keeps the refusal as its cause, so it still classifies as the
/// database being unreachable.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PoolerStartupParameterRejection.cs</code-under-test>
[Category("Shard1")]
public class PoolerStartupParameterRejectionTests {
  private static PostgresException _refusal(string sqlState, string message) => new(message, "FATAL", "FATAL", sqlState);

  [Test]
  [Arguments("08P01", "unsupported startup parameter: search_path", true)]
  [Arguments("08P01", "Unsupported startup parameter: options", true)]
  [Arguments("08P01", "prepared statement \"s1\" does not exist", false)]
  [Arguments("28P01", "unsupported startup parameter: search_path", false)]
  public async Task Matches_OnlyThePoolersRefusalOfAStartupParameterAsync(string sqlState, string message, bool expected) {
    await Assert.That(PoolerStartupParameterRejection.Matches(_refusal(sqlState, message))).IsEqualTo(expected);
  }

  [Test]
  public async Task Explain_NamesTheRemedy_AndKeepsTheRefusalAsItsCauseAsync() {
    var refusal = _refusal("08P01", "unsupported startup parameter: search_path");

    var explained = PoolerStartupParameterRejection.Explain(refusal);

    await Assert.That(explained.Message).Contains("unsupported startup parameter: search_path")
      .And.Contains("track_extra_parameters")
      .And.Contains("ignore_startup_parameters")
      .And.Contains("ALTER ROLE");
    await Assert.That(explained.InnerException).IsSameReferenceAs(refusal);
    await Assert.That(TransientDatabaseFailure.TryClassify(explained, out var failure) && failure.MeansDatabaseUnavailable).IsTrue()
      .Because("the workers back off on it as they did on the bare refusal");
  }
}
