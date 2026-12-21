// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

/// <summary>RED skeleton (#3257).</summary>
internal static class CleanupHorizonServer {
  internal const string SETTING = "whizbang.cleanup_horizon";
  internal const string DEDICATED = "dedicated";

  internal static Task<string> ConnectionStringAsync(CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  internal static Task<PerTestDatabase> CreateDatabaseAsync(string namePrefix, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  internal static Task DropDatabaseAsync(string name, CancellationToken cancellationToken) =>
    throw new NotImplementedException();
}
