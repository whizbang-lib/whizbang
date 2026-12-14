// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>Settles legacy collective applies once (#3028 D5). Declared for the phase 7 tests; not built yet.</summary>
public sealed class CollectiveLegacySettling : ICollectiveLegacySettling {
  /// <summary>Creates the settling pass.</summary>
  /// <param name="services">The scope's services.</param>
  /// <param name="database">The service's database.</param>
  public CollectiveLegacySettling(IServiceProvider services, PostgresArchiveConnection database) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(database);
  }

  /// <inheritdoc/>
  public Task<CollectiveLegacySettleResult> SettleAsync(Type modelType, bool dryRun, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException("#3028 P7: legacy settling does not exist yet.");
}
