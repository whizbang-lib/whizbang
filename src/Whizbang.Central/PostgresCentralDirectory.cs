// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// The central service's own tables, in the key database beside the keys (#2852): never in an application service's own
/// database, so the hosted shape keeps the same separation the key store does. Created on first use, like the key store's
/// tables, so a dedicated host needs no startup pipeline.
/// </summary>
internal sealed class PostgresCentralDirectory : ICentralDirectory, IAsyncDisposable {
  private readonly NpgsqlDataSource _dataSource;
  private readonly PostgresSubjectKeyStore _keys;
  private readonly string _schema;
  private readonly SemaphoreSlim _readyGate = new(1, 1);
  private volatile bool _ready;

  internal PostgresCentralDirectory(SubjectKeyDatabaseOptions keyDatabase, PostgresSubjectKeyStore keys) {
    ArgumentNullException.ThrowIfNull(keyDatabase);
    ArgumentNullException.ThrowIfNull(keys);
    _keys = keys;
    _schema = "\"" + keyDatabase.Schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    _dataSource = NpgsqlDataSource.Create(keyDatabase.ConnectionString!.Reveal());
  }

  public async ValueTask EnsureReadyAsync(CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask<CentralCredential> EnrollAsync(string service, string publicKeyPem, IReadOnlyCollection<string>? grants = null,
      CancellationToken cancellationToken = default) {
    throw new NotImplementedException();
  }

  public async ValueTask<bool> RevokeAsync(Guid credentialId, CancellationToken cancellationToken = default) {
    throw new NotImplementedException();
  }

  public async ValueTask MapExternalIdentityAsync(string issuer, string subject, string service, CancellationToken cancellationToken = default) {
    throw new NotImplementedException();
  }

  public async ValueTask<bool> UnmapExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken = default) {
    throw new NotImplementedException();
  }

  public async ValueTask<IReadOnlyList<CentralDestroyRecord>> ReadDestroyAuditAsync(int limit = 100, CancellationToken cancellationToken = default) {
    throw new NotImplementedException();
  }

  public async ValueTask<CredentialRecord?> FindCredentialAsync(Guid credentialId, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask<ServiceRecord?> FindExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask<bool> RecordAssertionAsync(string assertionId, DateTimeOffset expiresAt, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask<IReadOnlyList<SigningKeyRecord>> SigningKeysAsync(DateTimeOffset since, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask AddSigningKeyIfDueAsync(SigningKeyRecord key, DateTimeOffset dueBefore, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask<long> BeginDestroyAsync(CentralCaller caller, SubjectKeySelector selector, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask CompleteDestroyAsync(long id, IReadOnlyList<SubjectKeyRef> removed, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public async ValueTask DisposeAsync() {
    throw new NotImplementedException();
  }

  private static NpgsqlBatchCommand _command(string sql, params object[] values) {
    throw new NotImplementedException();
  }

  private static void _add(NpgsqlCommand command, params object[] values) {
    throw new NotImplementedException();
  }
}
