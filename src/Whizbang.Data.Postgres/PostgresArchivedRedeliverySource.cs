// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>#2970: the archive a Postgres origin reads through when it answers a redelivery request (not built yet).</summary>
/// <param name="database">The service's database.</param>
/// <param name="objects">The archive coordinator, when an object store is configured.</param>
/// <param name="logger">Where unreadable objects are reported.</param>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
public sealed class PostgresArchivedRedeliverySource(
    PostgresArchiveConnection database,
    PostgresObjectArchiveStore? objects = null,
    ILogger<PostgresArchivedRedeliverySource>? logger = null) : IArchivedRedeliverySource {
  private readonly object?[] _unused = [database, objects, logger];

  /// <inheritdoc />
  public Task<ArchivedRedeliverySelection> SelectAsync(RedeliveryRequest request, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException(_unused.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));

  /// <inheritdoc />
  public Task<ArchivedRedeliveryRead> ReadAsync(
      IReadOnlyList<ArchivedRedeliveryPosition> positions, RedeliveryRequest request, ArchivedRedeliveryBudget budget,
      CancellationToken cancellationToken = default) => throw new NotImplementedException();

  internal string SelectSql(RedeliveryRequest request) => throw new NotImplementedException(_unused.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));

  internal static void AddFilters(NpgsqlCommand command, RedeliveryRequest request) => throw new NotImplementedException();
}
