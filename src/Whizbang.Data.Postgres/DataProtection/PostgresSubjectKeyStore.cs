// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The separate-database <see cref="ISubjectKeyStore"/>: one row per (subject, class, purpose) in <c>wh_subjects</c> of a
/// dedicated key database reached over its own connection, each holding an independent data key wrapped under a key
/// encryption key (<see cref="Whizbang.Core.Offloads.IMessageBodyKeyWrapper"/>). A destroy deletes the rows. The store
/// refuses to start against the database that holds the service's event store or perspectives
/// (<see cref="VerifySeparateFromAsync"/>), so keys never sit beside the data they protect.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-key-database</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreTests.cs</tests>
public sealed class PostgresSubjectKeyStore : ISubjectKeyStore, IAsyncDisposable {
  /// <summary>Creates the store over its own data source.</summary>
  /// <param name="options">The key database settings.</param>
  /// <exception cref="InvalidOperationException">No connection string, or no key encryption key, is configured.</exception>
  public PostgresSubjectKeyStore(SubjectKeyDatabaseOptions options) => throw new NotImplementedException();

  /// <summary>The schema <c>wh_subjects</c> lives in.</summary>
  public string Schema => throw new NotImplementedException();

  /// <summary>Creates <c>wh_subjects</c> when it does not exist. Idempotent.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the table exists.</returns>
  public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

  /// <summary>
  /// Refuses a key database that is the service's own: same server (address, port and start time) and same database name.
  /// </summary>
  /// <param name="openServiceDatabase">Opens a connection to the database holding the service's event store.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the databases are distinct.</returns>
  /// <exception cref="SubjectKeyDatabaseRefusedException">The key database is the service's own.</exception>
  public Task VerifySeparateFromAsync(Func<CancellationToken, ValueTask<NpgsqlConnection>> openServiceDatabase, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask DisposeAsync() => throw new NotImplementedException();
}

/// <summary>
/// The subject key database is the database that holds the service's event store or perspectives. Keys beside the data
/// they protect would survive in the same backups and replicas, so the store does not start.
/// </summary>
/// <param name="message">What was compared.</param>
/// <docs>fundamentals/security/subject-data-protection#the-key-database</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreTests.cs</tests>
public sealed class SubjectKeyDatabaseRefusedException(string message) : InvalidOperationException(message);
