// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The index the end-of-life pick reads by (#3383). A test database has none of the framework's concurrent indexes, and the
/// pick reads another way without it, so a test of what is picked builds it to cover what a running service does.
/// </summary>
internal static class OpenStreamIndex {
  public const string NAME = "idx_stream_lifecycle_open_type";

  /// <summary>Builds the index the way the framework's index step does.</summary>
  public static async Task BuildAsync(string connectionString) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Name == NAME)) {
      _ = await ConcurrentIndexBuild.EnsureAsync(connection, "public", index, 120);
    }
  }
}
