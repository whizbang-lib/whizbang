// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Offloads;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// The central service's own tables, in the key database beside the keys (#2852): never in an application service's own
/// database, so the hosted shape keeps the same separation the key store does. Created on first use, like the key store's
/// tables, so a dedicated host needs no startup pipeline. Every time it writes comes from its <see cref="TimeProvider"/>,
/// the same clock the token issuer reads, never the database server's.
/// </summary>
internal sealed class PostgresCentralDirectory : ICentralDirectory, IAsyncDisposable {
  private readonly NpgsqlDataSource _dataSource;
  private readonly PostgresSubjectKeyStore _keys;
  private readonly string _quotedSchema;
  private readonly TimeProvider _timeProvider;
  private readonly SemaphoreSlim _readyGate = new(1, 1);
  private volatile bool _ready;

  internal PostgresCentralDirectory(SubjectKeyDatabaseOptions keyDatabase, PostgresSubjectKeyStore keys, TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(keyDatabase);
    ArgumentNullException.ThrowIfNull(keys);
    ArgumentNullException.ThrowIfNull(timeProvider);
    _keys = keys;
    _timeProvider = timeProvider;
    _quotedSchema = PgIdentifier.Quote(keyDatabase.Schema);
    _dataSource = NpgsqlDataSource.Create(keyDatabase.ConnectionString!.Reveal());
  }

  public async ValueTask EnsureReadyAsync(CancellationToken cancellationToken) {
    if (_ready) {
      return;
    }
    // One creation at a time; a caller that waited runs it again, which is idempotent, rather than reading a flag twice.
    await _readyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      await _keys.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
      await using var command = _dataSource.CreateCommand($"""
        CREATE TABLE IF NOT EXISTS {_quotedSchema}.wh_central_services (
          service TEXT PRIMARY KEY,
          grants TEXT[] NOT NULL,
          created_at TIMESTAMPTZ NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS {_quotedSchema}.wh_central_credentials (
          credential_id UUID PRIMARY KEY,
          service TEXT NOT NULL REFERENCES {_quotedSchema}.wh_central_services (service),
          public_key BYTEA NOT NULL,
          created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
          revoked_at TIMESTAMPTZ NULL);
        CREATE TABLE IF NOT EXISTS {_quotedSchema}.wh_central_external_identities (
          issuer TEXT NOT NULL,
          subject TEXT NOT NULL,
          service TEXT NOT NULL REFERENCES {_quotedSchema}.wh_central_services (service),
          created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
          PRIMARY KEY (issuer, subject));
        CREATE TABLE IF NOT EXISTS {_quotedSchema}.wh_central_signing_keys (
          key_id TEXT PRIMARY KEY,
          wrapped_private_key BYTEA NOT NULL,
          kek_id TEXT NOT NULL,
          public_key BYTEA NOT NULL,
          created_at TIMESTAMPTZ NOT NULL);
        CREATE TABLE IF NOT EXISTS {_quotedSchema}.wh_central_assertions (
          assertion_id TEXT PRIMARY KEY,
          expires_at TIMESTAMPTZ NOT NULL);
        CREATE TABLE IF NOT EXISTS {_quotedSchema}.wh_central_destroy_audit (
          id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          caller TEXT NOT NULL,
          identity TEXT NOT NULL,
          selector JSONB NOT NULL,
          requested_at TIMESTAMPTZ NOT NULL DEFAULT now(),
          removed JSONB NULL,
          completed_at TIMESTAMPTZ NULL);
        -- #3065: a record's subject ids are sealed while the key database pseudonymizes them, under the pepper it names.
        ALTER TABLE {_quotedSchema}.wh_central_destroy_audit ADD COLUMN IF NOT EXISTS selector_sealed BYTEA[] NULL;
        ALTER TABLE {_quotedSchema}.wh_central_destroy_audit ADD COLUMN IF NOT EXISTS pepper_id TEXT NULL;
        """);
      await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      // #3089: a key encryption key retired while keys, or a signing key, are still under it stops the service here.
      await _keys.VerifyKeyEncryptionKeysAsync(cancellationToken).ConfigureAwait(false);
      await _verifySigningKeysAsync(cancellationToken).ConfigureAwait(false);
      _ready = true;
    } finally {
      _readyGate.Release();
    }
  }

  public async ValueTask<CentralCredential> EnrollAsync(string service, string publicKeyPem, IReadOnlyCollection<string>? grants = null,
      CancellationToken cancellationToken = default) {
    var name = CentralEnrollmentRules.Service(service);
    var publicKey = CentralEnrollmentRules.PublicKey(publicKeyPem);
    var asked = CentralEnrollmentRules.Grants(grants);
    var credentialId = (Guid)TrackedGuid.New();
    await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
    await using var batch = _dataSource.CreateBatch();
    batch.BatchCommands.Add(_command($"""
      INSERT INTO {_quotedSchema}.wh_central_services (service, grants) VALUES ($1, $2)
      ON CONFLICT (service) DO UPDATE SET grants = CASE WHEN $3 THEN EXCLUDED.grants ELSE {_quotedSchema}.wh_central_services.grants END
      RETURNING grants
      """, name, asked.ToArray(), grants is not null));
    batch.BatchCommands.Add(_command(
      $"INSERT INTO {_quotedSchema}.wh_central_credentials (credential_id, service, public_key) VALUES ($1, $2, $3)",
      credentialId, name, publicKey));
    string[] stored;
    await using (var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      stored = reader.GetFieldValue<string[]>(0);
    }
    return new CentralCredential(name, credentialId, stored);
  }

  public async ValueTask<bool> RevokeAsync(Guid credentialId, CancellationToken cancellationToken = default) {
    await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateCommand(
      $"UPDATE {_quotedSchema}.wh_central_credentials SET revoked_at = $2 WHERE credential_id = $1 AND revoked_at IS NULL");
    _add(command, credentialId, _timeProvider.GetUtcNow());
    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
  }

  public async ValueTask MapExternalIdentityAsync(string issuer, string subject, string service, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
    ArgumentException.ThrowIfNullOrWhiteSpace(subject);
    var name = CentralEnrollmentRules.Service(service);
    await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateCommand($"""
      INSERT INTO {_quotedSchema}.wh_central_external_identities (issuer, subject, service)
      SELECT $1, $2, service FROM {_quotedSchema}.wh_central_services WHERE service = $3
      ON CONFLICT (issuer, subject) DO UPDATE SET service = EXCLUDED.service
      """);
    _add(command, issuer, subject, name);
    if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0) {
      throw new InvalidOperationException(
        $"'{name}' is not an enrolled service: enroll it (whizbang central enroll) before mapping an external identity to it.");
    }
  }

  public async ValueTask<bool> UnmapExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken = default) {
    await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateCommand(
      $"DELETE FROM {_quotedSchema}.wh_central_external_identities WHERE issuer = $1 AND subject = $2");
    _add(command, issuer, subject);
    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
  }

  public async ValueTask<IReadOnlyList<CentralDestroyRecord>> ReadDestroyAuditAsync(int limit = 100, CancellationToken cancellationToken = default) {
    await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
    // Each record joins the erasure its destroy appended, which names it (#2852): the feed entry is written in the
    // destroy's own transaction, so a record whose completion was lost still reads what it removed, and when.
    await using var command = _dataSource.CreateCommand($"""
      SELECT a.id, a.caller, a.identity, a.selector::text, a.requested_at, a.removed::text, a.completed_at,
        e.sequence, e.removed_subjects, e.removed_classes, e.removed_purposes, e.erased_at, a.selector_sealed, e.removed_sealed
      FROM {_quotedSchema}.wh_central_destroy_audit a
      LEFT JOIN {_quotedSchema}.wh_subject_erasures e ON e.requested_by = 'central-audit:' || a.id
      ORDER BY a.id DESC LIMIT $1
      """);
    command.Parameters.Add(new NpgsqlParameter { Value = limit });
    var identity = await _keys.IdentityAsync(cancellationToken).ConfigureAwait(false);
    List<CentralDestroyRecord> records = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      long? sequence = reader.IsDBNull(7) ? null : reader.GetInt64(7);
      // What the completion recorded; else, when the destroy's erasure exists, what the erasure recorded.
      IReadOnlyList<SubjectKeyRef>? removed = null;
      DateTimeOffset? completedAt = null;
      if (sequence is not null) {
        removed = _refs(PostgresSubjectKeyStore.RevealAll(identity, (Guid[])reader[8], PostgresSubjectKeyStore.OrNull<byte[]?[]>(reader, 13)),
          (string[])reader[9], (string[])reader[10]);
        completedAt = reader.GetFieldValue<DateTimeOffset>(11);
      }
      if (!reader.IsDBNull(5)) {
        removed = [.. JsonSerializer.Deserialize(reader.GetString(5), CentralJsonContext.Default.RefsResponse)!.Refs.Select(static r => r.ToRef())];
        completedAt = reader.GetFieldValue<DateTimeOffset>(6);
      }
      records.Add(new CentralDestroyRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
        _revealSelector(identity, reader.GetString(3), PostgresSubjectKeyStore.OrNull<byte[]?[]>(reader, 12)),
        reader.GetFieldValue<DateTimeOffset>(4), removed, completedAt) { ErasureSequence = sequence });
    }
    return records;
  }

  // A record's selector as it was asked (#3065): its sealed subject ids put back.
  private static string _revealSelector(SubjectIdentity identity, string selector, byte[]?[]? sealedSubjects) {
    if (sealedSubjects is null) {
      return selector;
    }
    var wire = JsonSerializer.Deserialize(selector, CentralJsonContext.Default.SelectorWire)! with {
      Subjects = [.. sealedSubjects.Select(s => identity.Reveal(Guid.Empty, s))],
    };
    return JsonSerializer.Serialize(wire, CentralJsonContext.Default.SelectorWire);
  }

  // A selector as a record keeps it: its subject ids sealed beside it while they are pseudonymized, else in it.
  private static (string Selector, byte[]?[]? Sealed) _sealSelector(SubjectIdentity identity, SelectorWire selector) =>
    identity.PepperId is null || selector.Subjects is null
      ? (JsonSerializer.Serialize(selector, CentralJsonContext.Default.SelectorWire), null)
      : (JsonSerializer.Serialize(selector with { Subjects = null }, CentralJsonContext.Default.SelectorWire), [.. selector.Subjects.Select(identity.Seal)]);

  private static List<SubjectKeyRef> _refs(Guid[] subjects, string[] classes, string[] purposes) =>
    [.. subjects.Select((subject, i) => new SubjectKeyRef(subject, classes[i], purposes[i]))];

  public async ValueTask<CredentialRecord?> FindCredentialAsync(Guid credentialId, CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateCommand($"""
      SELECT c.service, s.grants, c.public_key, c.revoked_at IS NOT NULL
      FROM {_quotedSchema}.wh_central_credentials c JOIN {_quotedSchema}.wh_central_services s ON s.service = c.service
      WHERE c.credential_id = $1
      """);
    command.Parameters.Add(new NpgsqlParameter { Value = credentialId });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? new CredentialRecord(credentialId, reader.GetString(0), reader.GetFieldValue<string[]>(1), (byte[])reader[2], reader.GetBoolean(3))
      : null;
  }

  public async ValueTask<ServiceRecord?> FindExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateCommand($"""
      SELECT s.service, s.grants
      FROM {_quotedSchema}.wh_central_external_identities e JOIN {_quotedSchema}.wh_central_services s ON s.service = e.service
      WHERE e.issuer = $1 AND e.subject = $2
      """);
    _add(command, issuer, subject);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? new ServiceRecord(reader.GetString(0), reader.GetFieldValue<string[]>(1))
      : null;
  }

  public async ValueTask<bool> RecordAssertionAsync(string assertionId, DateTimeOffset expiresAt, CancellationToken cancellationToken) {
    // Expired ids go as new ones arrive: an expired assertion is refused for its expiry, so its id need not be kept.
    await using var batch = _dataSource.CreateBatch();
    batch.BatchCommands.Add(_command($"DELETE FROM {_quotedSchema}.wh_central_assertions WHERE expires_at < $1",
      _timeProvider.GetUtcNow().AddHours(-1)));
    batch.BatchCommands.Add(_command(
      $"INSERT INTO {_quotedSchema}.wh_central_assertions (assertion_id, expires_at) VALUES ($1, $2) ON CONFLICT DO NOTHING",
      assertionId, expiresAt));
    await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    return batch.BatchCommands[1].RecordsAffected == 1;
  }

  public async ValueTask<IReadOnlyList<SigningKeyRecord>> SigningKeysAsync(DateTimeOffset since, CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateCommand($"""
      SELECT key_id, wrapped_private_key, kek_id, public_key, created_at
      FROM {_quotedSchema}.wh_central_signing_keys WHERE created_at > $1 ORDER BY created_at DESC, key_id
      """);
    command.Parameters.Add(new NpgsqlParameter { Value = since });
    List<SigningKeyRecord> keys = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      keys.Add(new SigningKeyRecord(reader.GetString(0), (byte[])reader[1], reader.GetString(2), (byte[])reader[3],
        reader.GetFieldValue<DateTimeOffset>(4)));
    }
    return keys;
  }

  public async ValueTask AddSigningKeyIfDueAsync(SigningKeyRecord key, DateTimeOffset dueBefore, CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateCommand($"""
      INSERT INTO {_quotedSchema}.wh_central_signing_keys (key_id, wrapped_private_key, kek_id, public_key, created_at)
      SELECT $1, $2, $3, $4, $5
      WHERE NOT EXISTS (SELECT 1 FROM {_quotedSchema}.wh_central_signing_keys WHERE created_at > $6)
      """);
    _add(command, key.KeyId, key.WrappedPrivateKey, key.KekId, key.PublicKey, key.CreatedAt, dueBefore);
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>How many signing keys each key encryption key wraps (#3089).</summary>
  internal async ValueTask<IReadOnlyList<(string KekId, long Keys)>> SigningKeysByKeyEncryptionKeyAsync(CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateCommand(
      $"SELECT kek_id, count(*) FROM {_quotedSchema}.wh_central_signing_keys GROUP BY kek_id ORDER BY kek_id");
    List<(string KekId, long Keys)> found = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      found.Add((reader.GetString(0), reader.GetInt64(1)));
    }
    return found;
  }

  // Unwraps one signing key under each key encryption key other than the current one (#3089): one no configured key
  // unwraps was retired too early, and the service refuses to start rather than fail to sign later.
  private async ValueTask _verifySigningKeysAsync(CancellationToken cancellationToken) {
    var wrapper = _keys.Wrapper;
    foreach (var (kekId, count) in await SigningKeysByKeyEncryptionKeyAsync(cancellationToken).ConfigureAwait(false)) {
      if (kekId == wrapper.KeyId) {
        continue;
      }
      await using var command = _dataSource.CreateCommand(
        $"SELECT key_id, wrapped_private_key FROM {_quotedSchema}.wh_central_signing_keys WHERE kek_id = $1 ORDER BY key_id LIMIT 1");
      _add(command, kekId);
      string keyId;
      byte[] wrapped;
      await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        keyId = reader.GetString(0);
        wrapped = (byte[])reader[1];
      }
      try {
        var privateKey = (await wrapper.UnwrapAsync(wrapped, kekId, CentralSigningKeys.AssociatedData(keyId), cancellationToken).ConfigureAwait(false)).ToArray();
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
      } catch (System.Security.Cryptography.CryptographicException unwrapFailed) {
        throw new SubjectKeyEncryptionKeyRetiredException(kekId, count, unwrapFailed);
      }
    }
  }

  /// <summary>How many signing keys there are, and how many are wrapped under another key than <paramref name="kekId"/> (#3065).</summary>
  internal async ValueTask<(long Total, long Remaining)> SigningKeyWrapsAsync(string kekId, CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateCommand(
      $"SELECT count(*), count(*) FILTER (WHERE kek_id <> $1) FROM {_quotedSchema}.wh_central_signing_keys");
    _add(command, kekId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  /// <summary>
  /// Re-wraps every signing key that is under another key encryption key under <paramref name="wrapper"/>'s (#3065), as a
  /// backend migration does every key; returns how many it re-wrapped. They are few: one per rotation period.
  /// </summary>
  internal async ValueTask<int> RewrapSigningKeysAsync(IMessageBodyKeyWrapper wrapper, CancellationToken cancellationToken) {
    List<(string KeyId, byte[] Wrapped, string KekId)> keys = [];
    await using (var command = _dataSource.CreateCommand(
      $"SELECT key_id, wrapped_private_key, kek_id FROM {_quotedSchema}.wh_central_signing_keys WHERE kek_id <> $1 ORDER BY key_id")) {
      _add(command, wrapper.KeyId);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        keys.Add((reader.GetString(0), (byte[])reader[1], reader.GetString(2)));
      }
    }
    var rewrapped = 0;
    foreach (var (keyId, wrapped, kekId) in keys) {
      var associatedData = CentralSigningKeys.AssociatedData(keyId);
      var privateKey = (await wrapper.UnwrapAsync(wrapped, kekId, associatedData, cancellationToken).ConfigureAwait(false)).ToArray();
      try {
        var rewrap = await wrapper.WrapAsync(privateKey, associatedData, cancellationToken).ConfigureAwait(false);
        await using var update = _dataSource.CreateCommand(
          $"UPDATE {_quotedSchema}.wh_central_signing_keys SET wrapped_private_key = $1, kek_id = $2 WHERE key_id = $3 AND kek_id = $4");
        _add(update, rewrap.ToArray(), wrapper.KeyId, keyId, kekId);
        rewrapped += await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      } finally {
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
      }
    }
    return rewrapped;
  }

  /// <summary>How many destroy audit records there are, and how many keep subject ids in another form than <paramref name="pepperId"/> (#3065).</summary>
  internal async ValueTask<(long Total, long Remaining)> AuditFormsAsync(string? pepperId, CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateCommand(
      $"SELECT count(*), count(*) FILTER (WHERE pepper_id IS DISTINCT FROM $1) FROM {_quotedSchema}.wh_central_destroy_audit");
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)pepperId ?? DBNull.Value });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  /// <summary>
  /// Rewrites at most <paramref name="max"/> destroy audit records whose subject ids are in another form than the key
  /// database's now (#3065): the selector's ids sealed or as themselves, and the removed ids left to the erasure the destroy
  /// appended, which holds them in the same form. Returns how many it rewrote.
  /// </summary>
  internal async ValueTask<int> RestoreAuditAsync(int max, CancellationToken cancellationToken) {
    var identity = await _keys.IdentityAsync(cancellationToken).ConfigureAwait(false);
    List<(long Id, string Selector, bool KeepRemoved)> records = [];
    await using (var command = _dataSource.CreateCommand($"""
      SELECT id, selector::text, selector_sealed, removed IS NULL OR removed->'refs' = '[]'::jsonb
      FROM {_quotedSchema}.wh_central_destroy_audit WHERE pepper_id IS DISTINCT FROM $1 ORDER BY id LIMIT $2
      """)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter { Value = max });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        records.Add((reader.GetInt64(0), _revealSelector(identity, reader.GetString(1), PostgresSubjectKeyStore.OrNull<byte[]?[]>(reader, 2)),
          reader.GetBoolean(3)));
      }
    }
    foreach (var (id, selector, keepRemoved) in records) {
      var (selectorJson, sealedSubjects) = _sealSelector(identity, JsonSerializer.Deserialize(selector, CentralJsonContext.Default.SelectorWire)!);
      await using var update = _dataSource.CreateCommand($"""
        UPDATE {_quotedSchema}.wh_central_destroy_audit
        SET selector = $2, selector_sealed = $3, pepper_id = $4, removed = CASE WHEN $5 THEN removed END
        WHERE id = $1
        """);
      update.Parameters.Add(new NpgsqlParameter { Value = id });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = selectorJson });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = (object?)sealedSubjects ?? DBNull.Value });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
      // A record's own removed ids give way to the erasure's, which the conversion keeps in the current form; one that
      // removed nothing keeps its empty set.
      update.Parameters.Add(new NpgsqlParameter { Value = keepRemoved });
      await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return records.Count;
  }

  public async ValueTask<long> BeginDestroyAsync(CentralCaller caller, SubjectKeySelector selector, CancellationToken cancellationToken) {
    var identity = await _keys.IdentityAsync(cancellationToken).ConfigureAwait(false);
    var (selectorJson, sealedSubjects) = _sealSelector(identity, SelectorWire.From(selector));
    await using var command = _dataSource.CreateCommand($"""
      INSERT INTO {_quotedSchema}.wh_central_destroy_audit (caller, identity, selector, requested_at, selector_sealed, pepper_id)
      VALUES ($1, $2, $3, $4, $5, $6) RETURNING id
      """);
    _add(command, caller.Service, caller.Identity);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = selectorJson });
    command.Parameters.Add(new NpgsqlParameter { Value = _timeProvider.GetUtcNow() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = (object?)sealedSubjects ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  public async ValueTask CompleteDestroyAsync(long id, IReadOnlyList<SubjectKeyRef> removed, CancellationToken cancellationToken) {
    // #3065: while subject ids are pseudonymized a record keeps no removed ids of its own: the erasure its destroy appended
    // holds them sealed, and reading the record reads them from there. A destroy that removed nothing records that.
    var identity = await _keys.IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateCommand(
      $"UPDATE {_quotedSchema}.wh_central_destroy_audit SET removed = $2, completed_at = $3 WHERE id = $1");
    command.Parameters.Add(new NpgsqlParameter { Value = id });
    command.Parameters.Add(new NpgsqlParameter {
      NpgsqlDbType = NpgsqlDbType.Jsonb,
      Value = identity.PepperId is not null && removed.Count > 0
        ? DBNull.Value
        : JsonSerializer.Serialize(new RefsResponse([.. removed.Select(KeyRefWire.From)]), CentralJsonContext.Default.RefsResponse),
    });
    command.Parameters.Add(new NpgsqlParameter { Value = _timeProvider.GetUtcNow() });
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  public async ValueTask DisposeAsync() {
    _readyGate.Dispose();
    await _dataSource.DisposeAsync().ConfigureAwait(false);
  }

  private static NpgsqlBatchCommand _command(string sql, params object[] values) {
    var command = new NpgsqlBatchCommand(sql);
    foreach (var value in values) {
      command.Parameters.Add(new NpgsqlParameter { Value = value });
    }
    return command;
  }

  private static void _add(NpgsqlCommand command, params object[] values) {
    foreach (var value in values) {
      command.Parameters.Add(new NpgsqlParameter { Value = value });
    }
  }
}
