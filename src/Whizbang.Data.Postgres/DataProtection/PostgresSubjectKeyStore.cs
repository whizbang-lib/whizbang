// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Offloads;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The separate-database <see cref="ISubjectKeyStore"/>: one row per (subject, class, purpose) in <c>wh_subjects</c> of a
/// dedicated key database reached over its own connection, each holding an independent data key wrapped under a key
/// encryption key (<see cref="IMessageBodyKeyWrapper"/>). A destroy deletes the rows. The store refuses to start against the
/// database that holds the service's event store or perspectives (<see cref="VerifySeparateFromAsync"/>), so keys never sit
/// beside the data they protect.
/// </summary>
/// <remarks>
/// A deleted row survives in the key database's own write-ahead log and backups until they age out, so the key database's
/// backup retention bounds how long an erased key can be recovered; the data it protected is never in those backups.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#the-key-database</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreTests.cs</tests>
public sealed class PostgresSubjectKeyStore : ISubjectKeyStore, IAsyncDisposable {
  private const string WRAP_CONTEXT = "whizbang-subject-key";
  private const string INDEX_WRAP_CONTEXT = "whizbang-index-key";
  private readonly NpgsqlDataSource _dataSource;
  private readonly IMessageBodyKeyWrapper _wrapper;
  private readonly string _table;
  private readonly string _indexTable;
  private readonly string _erasureTable;
  private readonly string _erasureHeadTable;
  private readonly TimeProvider _time;

  /// <summary>Creates the store over its own data source.</summary>
  /// <param name="options">The key database settings.</param>
  /// <exception cref="InvalidOperationException">No connection string, or no key encryption key, is configured.</exception>
  /// <param name="timeProvider">The clock each erasure is dated on; the system clock when <see langword="null"/>.</param>
  public PostgresSubjectKeyStore(SubjectKeyDatabaseOptions options, TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(options);
    _time = timeProvider ?? TimeProvider.System;
    if (string.IsNullOrWhiteSpace(options.ConnectionString?.Reveal())) {
      throw new InvalidOperationException(
        $"The subject key database has no connection string: set {SubjectKeyDatabaseOptions.SECTION}:ConnectionString.");
    }
    _wrapper = options.KeyWrapper ?? (string.IsNullOrWhiteSpace(options.KeyEncryptionKey?.Reveal())
      ? throw new InvalidOperationException(
        $"The subject key database has no key encryption key: set {SubjectKeyDatabaseOptions.SECTION}:KeyEncryptionKey (32 "
        + "bytes in base64, from a secret store) or a KeyWrapper. Keys are never stored unwrapped.")
      : new LocalAesKeyWrapper(options.KeyEncryptionKeyId, Convert.FromBase64String(options.KeyEncryptionKey.Reveal())));
    Schema = options.Schema;
    _table = $"{SqlText.Identifier(options.Schema)}.wh_subjects";
    _indexTable = $"{SqlText.Identifier(options.Schema)}.wh_index_keys";
    _erasureTable = $"{SqlText.Identifier(options.Schema)}.wh_subject_erasures";
    _erasureHeadTable = $"{SqlText.Identifier(options.Schema)}.wh_subject_erasure_head";
    _dataSource = NpgsqlDataSource.Create(options.ConnectionString.Reveal());
  }

  /// <inheritdoc />
  /// <remarks>Applied in SQL against <c>wh_subjects.created_at</c>, which the store dates on its own clock.</remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreErasureFeedTests.cs</tests>
  public bool SupportsCreatedBefore => true;

  /// <summary>Where the subject pepper comes from; <see langword="null"/> when none is configured (#3065).</summary>
  internal ISubjectPepperSource? PepperSource { get; }

  /// <summary>The schema <c>wh_subjects</c> lives in.</summary>
  public string Schema { get; }

  /// <summary>
  /// Creates <c>wh_subjects</c>, <c>wh_index_keys</c> (one key per class and purpose for hashed lookups, #2918), and the
  /// erasure feed (<c>wh_subject_erasures</c> and its head, #2980), when they do not exist, and adds to a feed an earlier
  /// release created the columns that record an erasure's origin and age bound (#3009), whose earlier entries read as on
  /// demand. Idempotent.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the table exists.</returns>
  public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default) {
    await using var command = _dataSource.CreateWhizbangCommand($"""
      CREATE SCHEMA IF NOT EXISTS {SqlText.Identifier(Schema)};
      CREATE TABLE IF NOT EXISTS {_table} (
        subject_id UUID NOT NULL,
        data_class TEXT NOT NULL,
        purpose TEXT NOT NULL DEFAULT '',
        dek_id UUID NOT NULL UNIQUE,
        key_version INTEGER NOT NULL,
        wrapped_key BYTEA NOT NULL,
        kek_id TEXT NOT NULL,
        wrap_algorithm TEXT NOT NULL,
        created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
        PRIMARY KEY (subject_id, data_class, purpose));
      CREATE INDEX IF NOT EXISTS wh_subjects_class_purpose ON {_table} (data_class, purpose);
      CREATE INDEX IF NOT EXISTS wh_subjects_class_purpose_created ON {_table} (data_class, purpose, created_at);
      CREATE TABLE IF NOT EXISTS {_indexTable} (
        data_class TEXT NOT NULL,
        purpose TEXT NOT NULL DEFAULT '',
        dek_id UUID NOT NULL UNIQUE,
        key_version INTEGER NOT NULL,
        wrapped_key BYTEA NOT NULL,
        kek_id TEXT NOT NULL,
        wrap_algorithm TEXT NOT NULL,
        created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
        PRIMARY KEY (data_class, purpose));
      CREATE TABLE IF NOT EXISTS {_erasureTable} (
        sequence BIGINT PRIMARY KEY,
        selector_subjects UUID[],
        selector_classes TEXT[],
        selector_purposes TEXT[],
        removed_subjects UUID[] NOT NULL,
        removed_classes TEXT[] NOT NULL,
        removed_purposes TEXT[] NOT NULL,
        erased_at TIMESTAMPTZ NOT NULL DEFAULT now(),
        requested_by TEXT NULL);
      -- #2852: who asked for each erasure (the central service names its audit record); a feed created before has none.
      ALTER TABLE {_erasureTable} ADD COLUMN IF NOT EXISTS requested_by TEXT NULL;
      CREATE TABLE IF NOT EXISTS {_erasureHeadTable} (
        id BOOLEAN PRIMARY KEY DEFAULT true CHECK (id),
        sequence BIGINT NOT NULL);
      INSERT INTO {_erasureHeadTable} (id, sequence) VALUES (true, 0) ON CONFLICT (id) DO NOTHING;
      ALTER TABLE {_erasureTable} ADD COLUMN IF NOT EXISTS selector_created_before TIMESTAMPTZ;
      ALTER TABLE {_erasureTable} ADD COLUMN IF NOT EXISTS origin TEXT NOT NULL DEFAULT '{SubjectErasureOrigins.ON_DEMAND}';
      """);
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    _schemaEnsured.TrySetResult();
  }

  // #3018: completes once the tables exist, so the erasure follower's first poll does not ask for a feed that is not
  // there yet (the key database's startup step creates them, after refusing the service's own database).
  private readonly TaskCompletionSource _schemaEnsured = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>Completes once <see cref="EnsureSchemaAsync"/> has created the store's tables.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the tables exist.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreErasureFeedTests.cs:TheStore_SaysWhenItsTablesExistAsync</tests>
  public Task WhenSchemaEnsuredAsync(CancellationToken cancellationToken = default) => _schemaEnsured.Task.WaitAsync(cancellationToken);

  /// <summary>
  /// Refuses a key database that is the service's own: same server (address, port and start time) and same database name.
  /// </summary>
  /// <param name="openServiceDatabase">Opens a connection to the database holding the service's event store.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the databases are distinct.</returns>
  /// <exception cref="SubjectKeyDatabaseRefusedException">The key database is the service's own.</exception>
  public async Task VerifySeparateFromAsync(Func<CancellationToken, ValueTask<NpgsqlConnection>> openServiceDatabase, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(openServiceDatabase);
    string service;
    await using (var connection = await openServiceDatabase(cancellationToken).ConfigureAwait(false)) {
      service = await _identityAsync(connection, cancellationToken).ConfigureAwait(false);
    }
    string keys;
    await using (var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false)) {
      keys = await _identityAsync(connection, cancellationToken).ConfigureAwait(false);
    }
    if (string.Equals(service, keys, StringComparison.Ordinal)) {
      throw new SubjectKeyDatabaseRefusedException(
        $"The subject key database is the database that holds this service's event store and perspectives ({keys}). Keys "
        + "beside the data they protect survive in the same backups and replicas, so erasing them would erase nothing: give "
        + $"{SubjectKeyDatabaseOptions.SECTION}:ConnectionString a database of its own.");
    }
  }

  // The server and database a connection reaches: its address and port, the server's start time and the database name.
  private static async Task<string> _identityAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT current_database() || '@' || COALESCE(host(inet_server_addr()), 'local') || ':' || "
      + "COALESCE(inet_server_port(), 0)::text || ' started ' || pg_postmaster_start_time()::text", connection);
    return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    var found = new Dictionary<SubjectKeyRef, SubjectKey>(await GetManyAsync(refs, cancellationToken).ConfigureAwait(false));
    List<SubjectKeyRef> missing = [.. refs.Distinct().Where(r => !found.ContainsKey(r))];
    if (missing.Count == 0) {
      return found;
    }
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      INSERT INTO {_table} (subject_id, data_class, purpose, dek_id, key_version, wrapped_key, kek_id, wrap_algorithm, created_at)
      SELECT k.*, $9 FROM unnest($1::uuid[], $2::text[], $3::text[], $4::uuid[], $5::integer[], $6::bytea[], $7::text[], $8::text[]) AS k
      ON CONFLICT (subject_id, data_class, purpose) DO NOTHING
      """)) {
      var keys = new SubjectKey[missing.Count];
      var wrapped = new byte[missing.Count][];
      for (var i = 0; i < missing.Count; i++) {
        keys[i] = SubjectKey.CreateRandom();
        wrapped[i] = (await _wrapper.WrapAsync(keys[i].Material, _associatedData(missing[i], keys[i]), cancellationToken)
          .ConfigureAwait(false)).ToArray();
      }
      _addRefs(command, missing);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = keys.Select(static k => k.DekId).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = keys.Select(static k => k.Version).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = wrapped });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(_wrapper.KeyId, missing.Count).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(_wrapper.WrapAlgorithm, missing.Count).ToArray() });
      // #3009: a key's age runs from its creation, dated on the store's clock like an erasure, so a retention sweep and a
      // test measure it on the clock they are given.
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
      await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    // Read back what is stored: a concurrent writer may have created some of the keys first, and its keys win.
    foreach (var (reference, key) in await GetManyAsync(missing, cancellationToken).ConfigureAwait(false)) {
      found[reference] = key;
    }
    return found;
  }

  /// <inheritdoc />
  /// <remarks>
  /// Index keys live in <c>wh_index_keys</c>, apart from the subjects' keys, so no subject selector, however wide, destroys
  /// one; they are wrapped like subject keys, bound to their (class, purpose).
  /// </remarks>
  public async ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
      IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(slices);
    List<ProtectedIndexSlice> wanted = [.. slices.Distinct()];
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      INSERT INTO {_indexTable} (data_class, purpose, dek_id, key_version, wrapped_key, kek_id, wrap_algorithm)
      SELECT * FROM unnest($1::text[], $2::text[], $3::uuid[], $4::integer[], $5::bytea[], $6::text[], $7::text[])
      ON CONFLICT (data_class, purpose) DO NOTHING
      """)) {
      var keys = new SubjectKey[wanted.Count];
      var wrapped = new byte[wanted.Count][];
      for (var i = 0; i < wanted.Count; i++) {
        keys[i] = SubjectKey.CreateRandom();
        wrapped[i] = (await _wrapper.WrapAsync(keys[i].Material, _indexAssociatedData(wanted[i], keys[i].DekId, keys[i].Version), cancellationToken)
          .ConfigureAwait(false)).ToArray();
      }
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = wanted.Select(static s => s.DataClass).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = wanted.Select(static s => s.Purpose ?? string.Empty).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = keys.Select(static k => k.DekId).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = keys.Select(static k => k.Version).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = wrapped });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(_wrapper.KeyId, wanted.Count).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(_wrapper.WrapAlgorithm, wanted.Count).ToArray() });
      await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    // Read back what is stored: a concurrent writer's keys, and keys created before, win.
    List<(ProtectedIndexSlice Slice, Guid DekId, int Version, byte[] Wrapped, string KekId)> rows = [];
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      SELECT t.data_class, t.purpose, t.dek_id, t.key_version, t.wrapped_key, t.kek_id
      FROM {_indexTable} t
      JOIN unnest($1::text[], $2::text[]) AS r(data_class, purpose) ON t.data_class = r.data_class AND t.purpose = r.purpose
      """)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = wanted.Select(static s => s.DataClass).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = wanted.Select(static s => s.Purpose ?? string.Empty).ToArray() });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var purpose = reader.GetString(1);
        rows.Add((new ProtectedIndexSlice(reader.GetString(0), purpose.Length == 0 ? null : purpose),
          reader.GetGuid(2), reader.GetInt32(3), (byte[])reader[4], reader.GetString(5)));
      }
    }
    var found = new Dictionary<ProtectedIndexSlice, SubjectKey>(rows.Count);
    foreach (var (slice, dekId, version, wrapped, kekId) in rows) {
      var material = await _wrapper.UnwrapAsync(wrapped, kekId, _indexAssociatedData(slice, dekId, version), cancellationToken)
        .ConfigureAwait(false);
      found[slice] = new SubjectKey(dekId, version, material);
    }
    return found;
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    if (refs.Count == 0) {
      return new Dictionary<SubjectKeyRef, SubjectKey>();
    }
    await using var command = _dataSource.CreateWhizbangCommand($"""
      SELECT t.subject_id, t.data_class, t.purpose, t.dek_id, t.key_version, t.wrapped_key, t.kek_id
      FROM {_table} t
      JOIN unnest($1::uuid[], $2::text[], $3::text[]) AS r(subject_id, data_class, purpose)
        ON t.subject_id = r.subject_id AND t.data_class = r.data_class AND t.purpose = r.purpose
      """);
    _addRefs(command, [.. refs.Distinct()]);
    return await _readKeysAsync(command, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
      SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    await using var command = _dataSource.CreateWhizbangCommand(
      $"SELECT subject_id, data_class, purpose, dek_id, key_version, wrapped_key, kek_id FROM {_table} WHERE {SELECTOR_FILTER}");
    _addSelector(command, selector);
    return await _readKeysAsync(command, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    await using var command = _dataSource.CreateWhizbangCommand($"SELECT subject_id, data_class, purpose FROM {_table} WHERE {SELECTOR_FILTER}");
    _addSelector(command, selector);
    return await _readRefsAsync(command, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
      SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    return dryRun
      ? await DescribeAsync(selector, cancellationToken).ConfigureAwait(false)
      : await DestroyManyAsync(selector, requestedBy: null, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Destroys every key the selector matches, as <see cref="DestroyManyAsync(SubjectKeySelector, bool, CancellationToken)"/>
  /// does, and records <paramref name="requestedBy"/> in the erasure it appends, in the same statement (#2852): the central
  /// service names its audit record there, so the record and the feed cannot disagree about what was removed.
  /// </summary>
  /// <param name="selector">The keys to destroy; at least one axis must be constrained.</param>
  /// <param name="requestedBy">Who asked, kept with the erasure; <see langword="null"/> for no one named.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys removed.</returns>
  /// <exception cref="ArgumentException">The selector is fully open.</exception>
  /// <docs>fundamentals/security/central-service#destroy-audit</docs>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralDirectoryTests.cs</tests>
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
      SubjectKeySelector selector, string? requestedBy, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    // One statement, so one transaction: the keys go and the feed entry is appended together or not at all. The head row
    // is locked by the update until commit, so concurrent destroys take the next number in commit order, with no gap and
    // no number a follower can read before an earlier one commits. A destroy that removed nothing touches neither.
    await using var command = _dataSource.CreateWhizbangCommand($"""
      WITH removed AS (
        DELETE FROM {_table} WHERE {SELECTOR_FILTER} RETURNING subject_id, data_class, purpose),
      head AS (
        UPDATE {_erasureHeadTable} SET sequence = sequence + 1 WHERE id AND EXISTS (SELECT 1 FROM removed) RETURNING sequence),
      appended AS (
        INSERT INTO {_erasureTable}
          (sequence, selector_subjects, selector_classes, selector_purposes, removed_subjects, removed_classes, removed_purposes,
           erased_at, requested_by, selector_created_before, origin)
        SELECT head.sequence, $1, $2, $3, array_agg(r.subject_id), array_agg(r.data_class), array_agg(r.purpose), $5, $6, $4, $7
        FROM head CROSS JOIN removed r GROUP BY head.sequence
        RETURNING sequence)
      SELECT subject_id, data_class, purpose FROM removed
      """);
    _addSelector(command, selector);
    // Dated on the store's clock, so a feed's times are the deployment's and a test can drive them.
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)requestedBy ?? DBNull.Value });
    // #3009: why the erasure ran, so every service's tombstone and meters name it.
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = SubjectErasureOrigins.NameOf(selector.Origin) });
    return await _readRefsAsync(command, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// How many keys are wrapped under the current key encryption key and how many under another (#3065): a backend
  /// migration's dry run. Changes nothing.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The counts.</returns>
  /// <docs>fundamentals/security/central-service#backend-migration</docs>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralKeyMigrationTests.cs</tests>
  public async ValueTask<SubjectKeyRewrapStatus> GetRewrapStatusAsync(CancellationToken cancellationToken = default) {
    await using var command = _dataSource.CreateWhizbangCommand($"""
      SELECT (SELECT count(*) FROM {_table}), (SELECT count(*) FROM {_table} WHERE kek_id <> $1),
        (SELECT count(*) FROM {_indexTable}), (SELECT count(*) FROM {_indexTable} WHERE kek_id <> $1)
      """);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = _wrapper.KeyId });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new SubjectKeyRewrapStatus(_wrapper.KeyId, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
  }

  /// <summary>
  /// Re-wraps at most <paramref name="max"/> keys that are under another key encryption key under the current one (#3065),
  /// in subject key order after <paramref name="after"/>, then the index keys once the subject keys are done. A key keeps
  /// its id, version, material and age, so no data protected by it changes. A key destroyed meanwhile is skipped, and a key
  /// created meanwhile is already under the current key encryption key. Stopping between batches loses nothing: a key's
  /// wrap is its own progress, so a pass started again re-wraps only what is left.
  /// </summary>
  /// <param name="max">The most keys to re-wrap.</param>
  /// <param name="after">The last subject key the previous batch read; <see langword="null"/> to start a pass.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many keys were re-wrapped, and where the next batch starts.</returns>
  /// <exception cref="System.Security.Cryptography.CryptographicException">A key no configured key encryption key unwraps.</exception>
  /// <docs>fundamentals/security/central-service#backend-migration</docs>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralKeyMigrationTests.cs</tests>
  public async ValueTask<SubjectKeyRewrapBatch> RewrapAsync(int max, SubjectKeyRef? after = null, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
    // In primary key order after the cursor, so each batch reads on from where the last stopped, through the index.
    List<(SubjectKeyRef Reference, Guid DekId, int Version, byte[] Wrapped, string KekId)> rows = [];
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      SELECT subject_id, data_class, purpose, dek_id, key_version, wrapped_key, kek_id FROM {_table}
      WHERE kek_id <> $1 AND ($2::uuid IS NULL OR (subject_id, data_class, purpose) > ($2, $3, $4))
      ORDER BY subject_id, data_class, purpose LIMIT $5
      """)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = _wrapper.KeyId });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = after?.Subject ?? (object)DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = after?.DataClass ?? string.Empty });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = after?.Purpose ?? string.Empty });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = max });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        rows.Add((_reference(reader), reader.GetGuid(3), reader.GetInt32(4), (byte[])reader[5], reader.GetString(6)));
      }
    }
    var rewrapped = 0;
    if (rows.Count > 0) {
      var rewraps = new byte[rows.Count][];
      for (var i = 0; i < rows.Count; i++) {
        var (reference, dekId, version, wrapped, kekId) = rows[i];
        var associatedData = _associatedData(reference, dekId, version);
        var material = await _wrapper.UnwrapAsync(wrapped, kekId, associatedData, cancellationToken).ConfigureAwait(false);
        rewraps[i] = (await _wrapper.WrapAsync(material, associatedData, cancellationToken).ConfigureAwait(false)).ToArray();
      }
      // Only a row still holding the key and wrap that was read: one destroyed meanwhile is gone, and the update skips it.
      await using var update = _dataSource.CreateWhizbangCommand($"""
        UPDATE {_table} t SET wrapped_key = r.wrapped_key, kek_id = $7, wrap_algorithm = $8
        FROM unnest($1::uuid[], $2::text[], $3::text[], $4::uuid[], $5::text[], $6::bytea[]) AS r(subject_id, data_class, purpose, dek_id, kek_id, wrapped_key)
        WHERE t.subject_id = r.subject_id AND t.data_class = r.data_class AND t.purpose = r.purpose AND t.dek_id = r.dek_id AND t.kek_id = r.kek_id
        """);
      _addRefs(update, [.. rows.Select(static r => r.Reference)]);
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = rows.Select(static r => r.DekId).ToArray() });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = rows.Select(static r => r.KekId).ToArray() });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = rewraps });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = _wrapper.KeyId });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = _wrapper.WrapAlgorithm });
      rewrapped = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    if (rows.Count == max) {
      return new SubjectKeyRewrapBatch(rewrapped, rows[^1].Reference);
    }
    // The pass reached the end of the subject keys: the index keys, few, go in what is left of the batch.
    return new SubjectKeyRewrapBatch(rewrapped + await _rewrapIndexKeysAsync(max - rows.Count, cancellationToken).ConfigureAwait(false), null);
  }

  private async ValueTask<int> _rewrapIndexKeysAsync(int max, CancellationToken cancellationToken) {
    List<(ProtectedIndexSlice Slice, Guid DekId, int Version, byte[] Wrapped, string KekId)> rows = [];
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      SELECT data_class, purpose, dek_id, key_version, wrapped_key, kek_id FROM {_indexTable} WHERE kek_id <> $1
      ORDER BY data_class, purpose LIMIT $2
      """)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = _wrapper.KeyId });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = max });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var purpose = reader.GetString(1);
        rows.Add((new ProtectedIndexSlice(reader.GetString(0), purpose.Length == 0 ? null : purpose),
          reader.GetGuid(2), reader.GetInt32(3), (byte[])reader[4], reader.GetString(5)));
      }
    }
    var rewrapped = 0;
    foreach (var (slice, dekId, version, wrapped, kekId) in rows) {
      var associatedData = _indexAssociatedData(slice, dekId, version);
      var material = await _wrapper.UnwrapAsync(wrapped, kekId, associatedData, cancellationToken).ConfigureAwait(false);
      await using var update = _dataSource.CreateWhizbangCommand($"""
        UPDATE {_indexTable} SET wrapped_key = $1, kek_id = $2, wrap_algorithm = $3
        WHERE data_class = $4 AND purpose = $5 AND dek_id = $6 AND kek_id = $7
        """);
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bytea, Value = (await _wrapper.WrapAsync(material, associatedData, cancellationToken).ConfigureAwait(false)).ToArray() });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = _wrapper.KeyId });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = _wrapper.WrapAlgorithm });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = slice.DataClass });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = slice.Purpose ?? string.Empty });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = dekId });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = kekId });
      rewrapped += await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return rewrapped;
  }

  /// <inheritdoc />
  public async ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) {
    await using var command = _dataSource.CreateWhizbangCommand($"SELECT sequence FROM {_erasureHeadTable} WHERE id");
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
    await using var command = _dataSource.CreateWhizbangCommand($"""
      SELECT sequence, selector_subjects, selector_classes, selector_purposes, removed_subjects, removed_classes,
        removed_purposes, erased_at, selector_created_before, origin
      FROM {_erasureTable} WHERE sequence > $1 ORDER BY sequence LIMIT $2
      """);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = afterSequence });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = max });
    List<SubjectErasure> erasures = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var subjects = (Guid[])reader[4];
      var classes = (string[])reader[5];
      var purposes = (string[])reader[6];
      var removed = new SubjectKeyRef[subjects.Length];
      for (var i = 0; i < subjects.Length; i++) {
        removed[i] = new SubjectKeyRef(subjects[i], classes[i], purposes[i]);
      }
      var selector = new SubjectKeySelector {
        Subjects = reader.IsDBNull(1) ? null : (Guid[])reader[1],
        Classes = reader.IsDBNull(2) ? null : (string[])reader[2],
        Purposes = reader.IsDBNull(3) ? null : [.. ((string[])reader[3]).Select(static p => p.Length == 0 ? null : p)],
        CreatedBefore = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        Origin = SubjectErasureOrigins.Parse(reader.GetString(9)),
      };
      erasures.Add(new SubjectErasure(reader.GetInt64(0), selector, removed, reader.GetFieldValue<DateTimeOffset>(7)));
    }
    return erasures;
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

  private const string SELECTOR_FILTER =
    "($1::uuid[] IS NULL OR subject_id = ANY($1)) AND ($2::text[] IS NULL OR data_class = ANY($2)) "
    + "AND ($3::text[] IS NULL OR purpose = ANY($3)) AND ($4::timestamptz IS NULL OR created_at < $4)";

  private static void _addSelector(WhizbangNpgsqlCommand command, SubjectKeySelector selector) {
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = selector.Subjects?.ToArray() ?? (object)DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = selector.Classes?.ToArray() ?? (object)DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter {
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
      Value = selector.Purposes?.Select(static p => p ?? string.Empty).ToArray() ?? (object)DBNull.Value,
    });
    // #3009: the age bound of a retention sweep; only the store knows when a key was created.
    command.Parameters.Add(new NpgsqlParameter {
      NpgsqlDbType = NpgsqlDbType.TimestampTz,
      Value = selector.CreatedBefore?.UtcDateTime ?? (object)DBNull.Value,
    });
  }

  private static void _addRefs(WhizbangNpgsqlCommand command, List<SubjectKeyRef> refs) {
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = refs.Select(static r => r.Subject).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = refs.Select(static r => r.DataClass).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = refs.Select(static r => r.Purpose ?? string.Empty).ToArray() });
  }

  private async Task<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> _readKeysAsync(WhizbangNpgsqlCommand command, CancellationToken cancellationToken) {
    List<(SubjectKeyRef Reference, Guid DekId, int Version, byte[] Wrapped, string KekId)> rows = [];
    await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        rows.Add((_reference(reader), reader.GetGuid(3), reader.GetInt32(4), (byte[])reader[5], reader.GetString(6)));
      }
    }
    var keys = new Dictionary<SubjectKeyRef, SubjectKey>(rows.Count);
    foreach (var (reference, dekId, version, wrapped, kekId) in rows) {
      var material = await _wrapper.UnwrapAsync(wrapped, kekId, _associatedData(reference, dekId, version), cancellationToken)
        .ConfigureAwait(false);
      keys[reference] = new SubjectKey(dekId, version, material);
    }
    return keys;
  }

  private static async Task<IReadOnlyList<SubjectKeyRef>> _readRefsAsync(WhizbangNpgsqlCommand command, CancellationToken cancellationToken) {
    List<SubjectKeyRef> refs = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      refs.Add(_reference(reader));
    }
    return refs;
  }

  private static SubjectKeyRef _reference(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2));

  private static byte[] _associatedData(SubjectKeyRef reference, SubjectKey key) => _associatedData(reference, key.DekId, key.Version);

  // What a wrap binds beside the key id: the row it belongs to, so a wrapped key moved to another row does not unwrap.
  private static byte[] _associatedData(SubjectKeyRef reference, Guid dekId, int version) =>
    Encoding.UTF8.GetBytes($"{WRAP_CONTEXT}|{reference.Subject:N}|{reference.DataClass}|{reference.Purpose}|{dekId:N}|{version}");

  // An index key's wrap binds its (class, purpose), apart from any subject key's, so neither unwraps as the other.
  private static byte[] _indexAssociatedData(ProtectedIndexSlice slice, Guid dekId, int version) =>
    Encoding.UTF8.GetBytes($"{INDEX_WRAP_CONTEXT}|{slice.DataClass}|{slice.Purpose}|{dekId:N}|{version}");
}

/// <summary>
/// The subject key database is the database that holds the service's event store or perspectives. Keys beside the data
/// they protect would survive in the same backups and replicas, so the store does not start.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-key-database</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreTests.cs</tests>
public sealed class SubjectKeyDatabaseRefusedException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public SubjectKeyDatabaseRefusedException() {
  }

  /// <summary>Creates the exception with what was compared.</summary>
  /// <param name="message">What was compared.</param>
  public SubjectKeyDatabaseRefusedException(string message) : base(message) {
  }

  /// <summary>Creates the exception with what was compared and its cause.</summary>
  /// <param name="message">What was compared.</param>
  /// <param name="innerException">The cause.</param>
  public SubjectKeyDatabaseRefusedException(string message, Exception innerException) : base(message, innerException) {
  }
}
