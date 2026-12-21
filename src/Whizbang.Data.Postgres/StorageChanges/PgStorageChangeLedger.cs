// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052 // RED: stubs until the GREEN commit


using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Notifications;
using Whizbang.Core.StorageChanges;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres.StorageChanges;

/// <summary>
/// The storage change ledger in the service's own database (#3241; migration 1600): each source's saved position
/// (<c>wh_storage_change_cursors</c>) and the provider ids it dispatched (<c>wh_storage_change_dispatched</c>), so a
/// restart, or another instance taking a source over, resumes where the last reader left and a change delivered again is
/// not dispatched again. Registered by both Postgres drivers in place of the in-process ledger.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStorageChangeLedgerTests.cs</tests>
public sealed class PgStorageChangeLedger : IStorageChangeLedger {
  private readonly WhizbangNotificationOptions _options;
  private readonly IConfiguration _configuration;
  private readonly Func<INotificationConnectionStringFallback?> _connectionStringFallback;
  private readonly Func<ICoordinationDataSource?> _notificationDataSource;

  /// <summary>Creates the ledger over the driver's connection.</summary>
  /// <param name="options">The notification options, which name the connection.</param>
  /// <param name="configuration">The configuration the connection string is read from.</param>
  /// <param name="connectionStringFallback">The driver's connection string, when it has one.</param>
  /// <param name="notificationDataSource">The driver's data source, when it has one.</param>
  public PgStorageChangeLedger(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      INotificationConnectionStringFallback? connectionStringFallback = null,
      ICoordinationDataSource? notificationDataSource = null)
    : this(options, configuration, () => connectionStringFallback, () => notificationDataSource) {
  }

  internal PgStorageChangeLedger(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      Func<INotificationConnectionStringFallback?> connectionStringFallback,
      Func<ICoordinationDataSource?> notificationDataSource) {
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    _connectionStringFallback = connectionStringFallback;
    _notificationDataSource = notificationDataSource;
  }

  /// <inheritdoc />
  public Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  public Task SaveCursorAsync(string source, string cursor, CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  public Task<IReadOnlyCollection<string>> FindDispatchedAsync(
      string source, IReadOnlyCollection<string> providerEventIds, CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  public Task MarkDispatchedAsync(string source, string providerEventId, DateTimeOffset dispatchedAt, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<int> ForgetDispatchedAsync(string source, DateTimeOffset before, CancellationToken cancellationToken) =>
    throw new NotImplementedException();
}
