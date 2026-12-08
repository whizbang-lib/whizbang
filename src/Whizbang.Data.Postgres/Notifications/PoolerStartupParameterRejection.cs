// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>RED stub.</summary>
internal static class PoolerStartupParameterRejection {
  internal static bool Matches(PostgresException exception) => exception is null;

  internal static NpgsqlException Explain(PostgresException exception) => new(exception.MessageText, exception);
}
