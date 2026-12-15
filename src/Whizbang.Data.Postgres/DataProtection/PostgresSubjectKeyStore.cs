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
    Wrapper = options.CreateKeyWrapper() ?? throw new InvalidOperationException(
      $"The subject key database has no key encryption key: set {SubjectKeyDatabaseOptions.SECTION}:KeyEncryptionKey (32 "
      + "bytes in base64, from a secret store) or a KeyWrapper. Keys are never stored unwrapped.");
    Schema = options.Schema;
    _table = $"{SqlText.Identifier(options.Schema)}.wh_subjects";
    _indexTable = $"{SqlText.Identifier(options.Schema)}.wh_index_keys";
    _erasureTable = $"{SqlText.Identifier(options.Schema)}.wh_subject_erasures";
    _erasureHeadTable = $"{SqlText.Identifier(options.Schema)}.wh_subject_erasure_head";
    _dataSource = NpgsqlDataSource.Create(options.ConnectionString.Reveal());
    // #3065: the pepper is never in the key database; without one, subject ids are stored as themselves.
    _pseudonymize = options.PseudonymizeSubjects;
    PepperSource = options.PepperSource
      ?? (string.IsNullOrWhiteSpace(options.SubjectPepper?.Reveal()) ? null : new ConfiguredSubjectPepperSource(options));
    if (_pseudonymize && PepperSource is null) {
      throw new InvalidOperationException(
        $"The subject key database pseudonymizes subject ids ({SubjectKeyDatabaseOptions.SECTION}:PseudonymizeSubjects) but has no pepper: "
        + $"set {SubjectKeyDatabaseOptions.SECTION}:SubjectPepper (at least 32 bytes in base64, from a secret store, never the key database), "
        + "or a PepperSource.");
    }
  }

  private readonly bool _pseudonymize;

  /// <inheritdoc />
  /// <remarks>Applied in SQL against <c>wh_subjects.created_at</c>, which the store dates on its own clock.</remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreErasureFeedTests.cs</tests>
  public bool SupportsCreatedBefore => true;

  /// <summary>Where the subject pepper comes from; <see langword="null"/> when none is configured (#3065).</summary>
  internal ISubjectPepperSource? PepperSource { get; }

  /// <summary>How subject ids are stored now: as themselves, or hashed under the current pepper with every pepper readable.</summary>
  internal ValueTask<SubjectIdentity> IdentityAsync(CancellationToken cancellationToken) =>
    PepperSource is null ? ValueTask.FromResult(SubjectIdentity.Plain) : SubjectIdentity.LoadAsync(PepperSource, _pseudonymize, cancellationToken);

  /// <summary>The wrapper keys are wrapped and read under (#3089): what the central service's own keys are probed with too.</summary>
  internal IMessageBodyKeyWrapper Wrapper { get; }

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
      -- #3065: a pseudonymized row keeps its subject id sealed under the pepper it was hashed with; the feed keeps the
      -- sealed ids of what it removed and of its selector. NULL everywhere when subject ids are stored as themselves.
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS sealed_subject BYTEA NULL;
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS pepper_id TEXT NULL;
      ALTER TABLE {_erasureTable} ADD COLUMN IF NOT EXISTS selector_sealed BYTEA[] NULL;
      ALTER TABLE {_erasureTable} ADD COLUMN IF NOT EXISTS removed_sealed BYTEA[] NULL;
      ALTER TABLE {_erasureTable} ADD COLUMN IF NOT EXISTS pepper_id TEXT NULL;
      -- #3089: a key's earlier versions, kept on its row so an erasure, a re-wrap and a conversion move them with it; and
      -- when its current version became current (NULL: at its creation).
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS version_created_at TIMESTAMPTZ NULL;
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS previous_versions INTEGER[] NULL;
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS previous_wrapped BYTEA[] NULL;
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS previous_kek_ids TEXT[] NULL;
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS previous_created_at TIMESTAMPTZ[] NULL;
      -- #3089: when a key was last wrapped (NULL: at its creation), so the age of the oldest wrap in use is measured.
      ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS wrapped_at TIMESTAMPTZ NULL;
      ALTER TABLE {_indexTable} ADD COLUMN IF NOT EXISTS wrapped_at TIMESTAMPTZ NULL;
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
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      INSERT INTO {_table} (subject_id, data_class, purpose, dek_id, key_version, wrapped_key, kek_id, wrap_algorithm, created_at,
        sealed_subject, pepper_id)
      SELECT k.s, k.c, k.p, k.d, k.v, k.w, k.kek, k.alg, $9, k.sealed, $11
      FROM unnest($1::uuid[], $2::text[], $3::text[], $4::uuid[], $5::integer[], $6::bytea[], $7::text[], $8::text[], $10::bytea[])
        AS k(s, c, p, d, v, w, kek, alg, sealed)
      ON CONFLICT (subject_id, data_class, purpose) DO NOTHING
      """)) {
      var keys = new SubjectKey[missing.Count];
      var wrapped = new byte[missing.Count][];
      for (var i = 0; i < missing.Count; i++) {
        keys[i] = SubjectKey.CreateRandom();
        wrapped[i] = (await Wrapper.WrapAsync(keys[i].Material, _associatedData(missing[i], keys[i]), cancellationToken)
          .ConfigureAwait(false)).ToArray();
      }
      // #3065: each new row under the identity pseudonymization gives it, its subject id sealed beside it.
      _addRefs(command, [.. missing.Select(r => new SubjectKeyRef(identity.Store(r.Subject), r.DataClass, r.Purpose))]);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = keys.Select(static k => k.DekId).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = keys.Select(static k => k.Version).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = wrapped });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(Wrapper.KeyId, missing.Count).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(Wrapper.WrapAlgorithm, missing.Count).ToArray() });
      // #3009: a key's age runs from its creation, dated on the store's clock like an erasure, so a retention sweep and a
      // test measure it on the clock they are given.
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = missing.Select(r => identity.Seal(r.Subject)).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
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
      INSERT INTO {_indexTable} (data_class, purpose, dek_id, key_version, wrapped_key, kek_id, wrap_algorithm, created_at)
      SELECT k.*, $8 FROM unnest($1::text[], $2::text[], $3::uuid[], $4::integer[], $5::bytea[], $6::text[], $7::text[]) AS k
      ON CONFLICT (data_class, purpose) DO NOTHING
      """)) {
      var keys = new SubjectKey[wanted.Count];
      var wrapped = new byte[wanted.Count][];
      for (var i = 0; i < wanted.Count; i++) {
        keys[i] = SubjectKey.CreateRandom();
        wrapped[i] = (await Wrapper.WrapAsync(keys[i].Material, _indexAssociatedData(wanted[i], keys[i].DekId, keys[i].Version), cancellationToken)
          .ConfigureAwait(false)).ToArray();
      }
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = wanted.Select(static s => s.DataClass).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = wanted.Select(static s => s.Purpose ?? string.Empty).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = keys.Select(static k => k.DekId).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = keys.Select(static k => k.Version).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = wrapped });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(Wrapper.KeyId, wanted.Count).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = Enumerable.Repeat(Wrapper.WrapAlgorithm, wanted.Count).ToArray() });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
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
      var material = await Wrapper.UnwrapAsync(wrapped, kekId, _indexAssociatedData(slice, dekId, version), cancellationToken)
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
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateWhizbangCommand($"""
      SELECT t.subject_id, t.data_class, t.purpose, t.dek_id, t.key_version, t.wrapped_key, t.kek_id, t.sealed_subject
      FROM {_table} t
      JOIN unnest($1::uuid[], $2::text[], $3::text[]) AS r(subject_id, data_class, purpose)
        ON t.subject_id = r.subject_id AND t.data_class = r.data_class AND t.purpose = r.purpose
      """);
    // #3065: every form a row of each subject may be stored in: itself, and its hash under each pepper.
    _addRefs(command, [.. refs.Distinct().SelectMany(r => identity.Candidates(r.Subject).Select(c => new SubjectKeyRef(c, r.DataClass, r.Purpose)))]);
    return await _readKeysAsync(command, identity, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
      SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateWhizbangCommand(
      $"SELECT subject_id, data_class, purpose, dek_id, key_version, wrapped_key, kek_id, sealed_subject FROM {_table} WHERE {SELECTOR_FILTER}");
    _addSelector(command, selector, identity);
    return await _readKeysAsync(command, identity, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateWhizbangCommand($"SELECT subject_id, data_class, purpose, sealed_subject FROM {_table} WHERE {SELECTOR_FILTER}");
    _addSelector(command, selector, identity);
    return await _readRefsAsync(command, identity, cancellationToken).ConfigureAwait(false);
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
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    // #3065: the feed keeps each removed row's identity as stored and its sealed subject id, and the selector's subject ids
    // sealed, never in plain text while subject ids are pseudonymized. An entry records the pepper its ids are sealed under,
    // or '' when the rows it removed were in mixed forms (a conversion in progress), so the migration converts it.
    await using var command = _dataSource.CreateWhizbangCommand($"""
      WITH removed AS (
        DELETE FROM {_table} WHERE {SELECTOR_FILTER} RETURNING subject_id, data_class, purpose, sealed_subject, pepper_id),
      head AS (
        UPDATE {_erasureHeadTable} SET sequence = sequence + 1 WHERE id AND EXISTS (SELECT 1 FROM removed) RETURNING sequence),
      appended AS (
        INSERT INTO {_erasureTable}
          (sequence, selector_subjects, selector_classes, selector_purposes, removed_subjects, removed_classes, removed_purposes,
           erased_at, requested_by, selector_created_before, origin, selector_sealed, removed_sealed, pepper_id)
        SELECT head.sequence, $8, $2, $3, array_agg(r.subject_id), array_agg(r.data_class), array_agg(r.purpose), $5, $6, $4, $7,
          $9, array_agg(r.sealed_subject),
          CASE WHEN bool_and(r.pepper_id IS NOT DISTINCT FROM $10) THEN $10 ELSE '' END
        FROM head CROSS JOIN removed r GROUP BY head.sequence
        RETURNING sequence)
      SELECT subject_id, data_class, purpose, sealed_subject FROM removed
      """);
    _addSelector(command, selector, identity);
    // Dated on the store's clock, so a feed's times are the deployment's and a test can drive them.
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)requestedBy ?? DBNull.Value });
    // #3009: why the erasure ran, so every service's tombstone and meters name it.
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = SubjectErasureOrigins.NameOf(selector.Origin) });
    var (subjects, sealedSubjects) = _sealSelector(selector, identity);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)subjects ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = (object?)sealedSubjects ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
    return await _readRefsAsync(command, identity, cancellationToken).ConfigureAwait(false);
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
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateWhizbangCommand($"""
      SELECT (SELECT count(*) FROM {_table}), (SELECT count(*) FROM {_table} WHERE kek_id <> $1 OR pepper_id IS DISTINCT FROM $2 OR $1 <> ALL(COALESCE(previous_kek_ids, ARRAY[$1]))),
        (SELECT count(*) FROM {_indexTable}), (SELECT count(*) FROM {_indexTable} WHERE kek_id <> $1),
        (SELECT count(*) FROM {_erasureTable}), (SELECT count(*) FROM {_erasureTable} WHERE pepper_id IS DISTINCT FROM $2)
      """);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.KeyId });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var status = new SubjectKeyRewrapStatus(Wrapper.KeyId, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)) {
      PepperId = identity.PepperId,
      Erasures = reader.GetInt64(4),
      ErasuresRemaining = reader.GetInt64(5),
    };
    await reader.DisposeAsync().ConfigureAwait(false);
    var byKek = new Dictionary<string, long>(StringComparer.Ordinal);
    foreach (var (kekId, keys) in await _keysByKeyEncryptionKeyAsync(cancellationToken).ConfigureAwait(false)) {
      byKek[kekId] = keys;
    }
    await _observeOldestWrapAsync(cancellationToken).ConfigureAwait(false);
    return status with { ByKeyEncryptionKey = byKek };
  }

  /// <summary>Told how many keys each re-wrap batch re-wrapped (#3089): the service's meters.</summary>
  internal Action<long>? KeysRewrapped { get; set; }

  /// <summary>Told when the oldest key still held was wrapped, or that none is (#3089): the service's meters.</summary>
  internal Action<DateTimeOffset?>? OldestWrapObserved { get; set; }

  // The oldest wrap of any subject key (its versions are wrapped with it) or index key, when someone is told.
  private async Task _observeOldestWrapAsync(CancellationToken cancellationToken) {
    if (OldestWrapObserved is not { } observed) {
      return;
    }
    await using var command = _dataSource.CreateWhizbangCommand(
      $"SELECT min(w) FROM (SELECT COALESCE(wrapped_at, created_at) AS w FROM {_table} UNION ALL SELECT COALESCE(wrapped_at, created_at) FROM {_indexTable}) k");
    var oldest = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    observed(oldest is DateTime at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null);
  }

  /// <summary>
  /// Refuses a key database holding keys under a key encryption key no configured one unwraps (#3089): one that was retired
  /// before the re-wrap moved every key off it. One key under each key encryption key other than the current one is
  /// unwrapped as a probe; changes nothing.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when every key encryption key in use is configured.</returns>
  /// <exception cref="SubjectKeyEncryptionKeyRetiredException">A key encryption key in use is not configured.</exception>
  /// <docs>fundamentals/security/subject-data-protection#rotating-the-key-encryption-key</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresKeyEncryptionKeyRotationTests.cs</tests>
  public async Task VerifyKeyEncryptionKeysAsync(CancellationToken cancellationToken = default) {
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await _observeOldestWrapAsync(cancellationToken).ConfigureAwait(false);
    foreach (var (kekId, keys) in await _keysByKeyEncryptionKeyAsync(cancellationToken).ConfigureAwait(false)) {
      if (kekId == Wrapper.KeyId) {
        continue;
      }
      try {
        await _probeAsync(kekId, identity, cancellationToken).ConfigureAwait(false);
      } catch (System.Security.Cryptography.CryptographicException unwrapFailed) {
        throw new SubjectKeyEncryptionKeyRetiredException(kekId, keys, unwrapFailed);
      }
    }
  }

  // Each key encryption key keys are under, and how many: subject keys (every version) and index keys.
  private async Task<List<(string KekId, long Keys)>> _keysByKeyEncryptionKeyAsync(CancellationToken cancellationToken) {
    await using var command = _dataSource.CreateWhizbangCommand(
      $"SELECT kek_id, count(*) FROM (SELECT kek_id FROM {_table} UNION ALL SELECT unnest(previous_kek_ids) FROM {_table} "
      + $"UNION ALL SELECT kek_id FROM {_indexTable}) k GROUP BY kek_id ORDER BY kek_id");
    List<(string KekId, long Keys)> found = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      found.Add((reader.GetString(0), reader.GetInt64(1)));
    }
    return found;
  }

  // Unwraps one key under <paramref name="kekId"/>: every version of a subject key one of whose versions is under it,
  // else an index key.
  private async Task _probeAsync(string kekId, SubjectIdentity identity, CancellationToken cancellationToken) {
    await using (var command = _dataSource.CreateWhizbangCommand(
      $"SELECT {VERSION_COLUMNS} FROM {_table} t WHERE t.kek_id = $1 OR $1 = ANY(t.previous_kek_ids) LIMIT 1")) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = kekId });
      if ((await _readVersionsAsync(command, identity, cancellationToken).ConfigureAwait(false)).Count > 0) {
        return;
      }
    }
    await using var index = _dataSource.CreateWhizbangCommand(
      $"SELECT data_class, purpose, dek_id, key_version, wrapped_key FROM {_indexTable} WHERE kek_id = $1 LIMIT 1");
    index.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = kekId });
    await using var reader = await index.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var purpose = reader.GetString(1);
    await Wrapper.UnwrapAsync((byte[])reader[4], kekId,
      _indexAssociatedData(new ProtectedIndexSlice(reader.GetString(0), purpose.Length == 0 ? null : purpose), reader.GetGuid(2), reader.GetInt32(3)),
      cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Re-wraps at most <paramref name="max"/> keys that are under another key encryption key under the current one, and
  /// re-stores each whose subject id is in another form than the current one (#3065: pseudonymized under the current pepper,
  /// or as itself), in stored order after <paramref name="after"/>; once the keys are done, the index keys, then the erasure
  /// feed's entries. A key keeps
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
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    // In stored order after the cursor, so each batch reads on from where the last stopped, through the primary key.
    List<(SubjectKeyRef Stored, Guid Subject, Guid DekId, int Version, byte[] Wrapped, string KekId, int[]? Previous,
      byte[][]? PreviousWrapped, string[]? PreviousKekIds)> rows = [];
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      SELECT subject_id, data_class, purpose, dek_id, key_version, wrapped_key, kek_id, sealed_subject,
        previous_versions, previous_wrapped, previous_kek_ids FROM {_table}
      WHERE (kek_id <> $1 OR pepper_id IS DISTINCT FROM $6 OR $1 <> ALL(COALESCE(previous_kek_ids, ARRAY[$1])))
        AND ($2::uuid IS NULL OR (subject_id, data_class, purpose) > ($2, $3, $4))
      ORDER BY subject_id, data_class, purpose LIMIT $5
      """)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.KeyId });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = after?.Subject ?? (object)DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = after?.DataClass ?? string.Empty });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = after?.Purpose ?? string.Empty });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = max });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var stored = new SubjectKeyRef(reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
        rows.Add((stored, _reference(reader, identity, 7).Subject, reader.GetGuid(3), reader.GetInt32(4), (byte[])reader[5], reader.GetString(6),
          OrNull<int[]>(reader, 8), OrNull<byte[][]>(reader, 9), OrNull<string[]>(reader, 10)));
      }
    }
    var rewrapped = 0;
    if (rows.Count > 0) {
      // One statement per key, in one round trip: only a row still holding the key, version, wrap and form that were read
      // is changed; one destroyed, rotated or retired meanwhile is skipped and read again by the next pass.
      foreach (var row in rows) {
        var reference = new SubjectKeyRef(row.Subject, row.Stored.DataClass, row.Stored.Purpose);
        // A key's wrap binds its subject id, never the form it is stored in, so a re-hash leaves the wrap as it is.
        var associatedData = _associatedData(reference, row.DekId, row.Version);
        var material = await Wrapper.UnwrapAsync(row.Wrapped, row.KekId, associatedData, cancellationToken).ConfigureAwait(false);
        var rewrap = (await Wrapper.WrapAsync(material, associatedData, cancellationToken).ConfigureAwait(false)).ToArray();
        var previous = row.Previous ?? [];
        var previousRewraps = new byte[previous.Length][];
        for (var i = 0; i < previous.Length; i++) {
          var versionData = _associatedData(reference, row.DekId, previous[i]);
          var earlier = await Wrapper.UnwrapAsync(row.PreviousWrapped![i], row.PreviousKekIds![i], versionData, cancellationToken).ConfigureAwait(false);
          previousRewraps[i] = (await Wrapper.WrapAsync(earlier, versionData, cancellationToken).ConfigureAwait(false)).ToArray();
        }
        await using var update = _dataSource.CreateWhizbangCommand($"""
          UPDATE {_table} SET subject_id = $8, sealed_subject = $9, pepper_id = $10, wrapped_key = $11, kek_id = $12, wrap_algorithm = $13,
            previous_wrapped = $14, previous_kek_ids = $15, wrapped_at = $16
          WHERE subject_id = $1 AND data_class = $2 AND purpose = $3 AND dek_id = $4 AND key_version = $5 AND kek_id = $6
            AND previous_versions IS NOT DISTINCT FROM $7
          """);
        update.Parameters.AddRange(new NpgsqlParameter[] {
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = row.Stored.Subject },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = row.Stored.DataClass },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = row.Stored.Purpose ?? string.Empty },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = row.DekId },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = row.Version },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = row.KekId },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = (object?)row.Previous ?? DBNull.Value },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = identity.Store(row.Subject) },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bytea, Value = (object?)identity.Seal(row.Subject) ?? DBNull.Value },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bytea, Value = rewrap },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.KeyId },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.WrapAlgorithm },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = row.Previous is null ? DBNull.Value : previousRewraps },
            new NpgsqlParameter {
              NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
              Value = row.Previous is null ? DBNull.Value : Enumerable.Repeat(Wrapper.KeyId, previous.Length).ToArray(),
            },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime },
        });
        rewrapped += await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      }
    }
    if (rows.Count == max) {
      KeysRewrapped?.Invoke(rewrapped);
      return new SubjectKeyRewrapBatch(rewrapped, rows[^1].Stored);
    }
    // The pass reached the end of the keys: the index keys, few, then the feed's entries go in what is left of the batch.
    var left = max - rows.Count;
    var indexKeys = await _rewrapIndexKeysAsync(left, cancellationToken).ConfigureAwait(false);
    var erasures = await _restoreErasuresAsync(identity, left - indexKeys, cancellationToken).ConfigureAwait(false);
    KeysRewrapped?.Invoke(rewrapped + indexKeys);
    return new SubjectKeyRewrapBatch(rewrapped + indexKeys + erasures, null);
  }

  // Each feed entry not in the current form, rewritten in it (#3065): its removed ids stored and sealed as rows are, its
  // selector's ids sealed or as themselves. What it says is unchanged; followers read the same erasure.
  private async ValueTask<int> _restoreErasuresAsync(SubjectIdentity identity, int max, CancellationToken cancellationToken) {
    List<(long Sequence, Guid[]? Selector, Guid[] Removed)> entries = [];
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      SELECT sequence, selector_subjects, selector_sealed, removed_subjects, removed_sealed FROM {_erasureTable}
      WHERE pepper_id IS DISTINCT FROM $1 ORDER BY sequence LIMIT $2
      """)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = max });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        entries.Add((reader.GetInt64(0),
          _selectorSubjects(identity, OrNull<Guid[]>(reader, 1), OrNull<byte[]?[]>(reader, 2)),
          RevealAll(identity, (Guid[])reader[3], OrNull<byte[]?[]>(reader, 4))));
      }
    }
    foreach (var (sequence, selector, removed) in entries) {
      var (subjects, sealedSubjects) = _sealSelector(new SubjectKeySelector { Subjects = selector }, identity);
      await using var update = _dataSource.CreateWhizbangCommand($"""
        UPDATE {_erasureTable} SET selector_subjects = $2, selector_sealed = $3, removed_subjects = $4, removed_sealed = $5, pepper_id = $6
        WHERE sequence = $1
        """);
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = sequence });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)subjects ?? DBNull.Value });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = (object?)sealedSubjects ?? DBNull.Value });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = removed.Select(identity.Store).ToArray() });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = removed.Select(identity.Seal).ToArray() });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)identity.PepperId ?? DBNull.Value });
      await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return entries.Count;
  }

  private async ValueTask<int> _rewrapIndexKeysAsync(int max, CancellationToken cancellationToken) {
    List<(ProtectedIndexSlice Slice, Guid DekId, int Version, byte[] Wrapped, string KekId)> rows = [];
    await using (var command = _dataSource.CreateWhizbangCommand($"""
      SELECT data_class, purpose, dek_id, key_version, wrapped_key, kek_id FROM {_indexTable} WHERE kek_id <> $1
      ORDER BY data_class, purpose LIMIT $2
      """)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.KeyId });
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
      var material = await Wrapper.UnwrapAsync(wrapped, kekId, associatedData, cancellationToken).ConfigureAwait(false);
      await using var update = _dataSource.CreateWhizbangCommand($"""
        UPDATE {_indexTable} SET wrapped_key = $1, kek_id = $2, wrap_algorithm = $3, wrapped_at = $8
        WHERE data_class = $4 AND purpose = $5 AND dek_id = $6 AND kek_id = $7
        """);
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bytea, Value = (await Wrapper.WrapAsync(material, associatedData, cancellationToken).ConfigureAwait(false)).ToArray() });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.KeyId });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.WrapAlgorithm });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = slice.DataClass });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = slice.Purpose ?? string.Empty });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = dekId });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = kekId });
      update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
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
        removed_purposes, erased_at, selector_created_before, origin, selector_sealed, removed_sealed
      FROM {_erasureTable} WHERE sequence > $1 ORDER BY sequence LIMIT $2
      """);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = afterSequence });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = max });
    List<SubjectErasure> erasures = [];
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var subjects = RevealAll(identity, (Guid[])reader[4], OrNull<byte[]?[]>(reader, 11));
      var classes = (string[])reader[5];
      var purposes = (string[])reader[6];
      var removed = new SubjectKeyRef[subjects.Length];
      for (var i = 0; i < subjects.Length; i++) {
        removed[i] = new SubjectKeyRef(subjects[i], classes[i], purposes[i]);
      }
      var selector = new SubjectKeySelector {
        Subjects = _selectorSubjects(identity, OrNull<Guid[]>(reader, 1), OrNull<byte[]?[]>(reader, 10)),
        Classes = OrNull<string[]>(reader, 2),
        Purposes = reader.IsDBNull(3) ? null : [.. ((string[])reader[3]).Select(static p => p.Length == 0 ? null : p)],
        CreatedBefore = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        Origin = SubjectErasureOrigins.Parse(reader.GetString(9)),
      };
      erasures.Add(new SubjectErasure(reader.GetInt64(0), selector, removed, reader.GetFieldValue<DateTimeOffset>(7)));
    }
    return erasures;
  }

  /// <inheritdoc />
  /// <remarks>One read: each row carries its earlier versions, so a key never rotated costs nothing more.</remarks>
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    if (refs.Count == 0) {
      return new Dictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>();
    }
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateWhizbangCommand($"""
      SELECT {VERSION_COLUMNS} FROM {_table} t
      JOIN unnest($1::uuid[], $2::text[], $3::text[]) AS r(subject_id, data_class, purpose)
        ON t.subject_id = r.subject_id AND t.data_class = r.data_class AND t.purpose = r.purpose
      """);
    _addRefs(command, [.. refs.Distinct().SelectMany(r => identity.Candidates(r.Subject).Select(c => new SubjectKeyRef(c, r.DataClass, r.Purpose)))]);
    return (await _readVersionsAsync(command, identity, cancellationToken).ConfigureAwait(false))
      .ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<SubjectKey>)pair.Value);
  }

  /// <inheritdoc />
  /// <remarks>
  /// Each key's row is changed only if it still holds the version that was read, so of two concurrent rotations one makes
  /// the next version and the other reads it back. The key's age (<c>created_at</c>) is unchanged.
  /// </remarks>
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> RotateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    List<(SubjectKeyRef Stored, Guid Subject, Guid DekId, int Version)> rows = [];
    await using (var read = _dataSource.CreateWhizbangCommand($"""
      SELECT t.subject_id, t.data_class, t.purpose, t.dek_id, t.key_version, t.sealed_subject FROM {_table} t
      JOIN unnest($1::uuid[], $2::text[], $3::text[]) AS r(subject_id, data_class, purpose)
        ON t.subject_id = r.subject_id AND t.data_class = r.data_class AND t.purpose = r.purpose
      """)) {
      _addRefs(read, [.. refs.Distinct().SelectMany(r => identity.Candidates(r.Subject).Select(c => new SubjectKeyRef(c, r.DataClass, r.Purpose)))]);
      await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        rows.Add((new SubjectKeyRef(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)), _reference(reader, identity, 5).Subject,
          reader.GetGuid(3), reader.GetInt32(4)));
      }
    }
    var now = _time.GetUtcNow().UtcDateTime;
    foreach (var row in rows) {
      var next = row.Version + 1;
      var material = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SubjectKey.KEY_BYTES);
      var reference = new SubjectKeyRef(row.Subject, row.Stored.DataClass, row.Stored.Purpose);
      var wrapped = (await Wrapper.WrapAsync(material, _associatedData(reference, row.DekId, next), cancellationToken).ConfigureAwait(false)).ToArray();
      System.Security.Cryptography.CryptographicOperations.ZeroMemory(material);
      // The current version joins the earlier ones as it is wrapped; the new one takes its place.
      await using var update = _dataSource.CreateWhizbangCommand($"""
          UPDATE {_table} SET
            previous_versions = COALESCE(previous_versions, ARRAY[]::integer[]) || key_version,
            previous_wrapped = COALESCE(previous_wrapped, ARRAY[]::bytea[]) || wrapped_key,
            previous_kek_ids = COALESCE(previous_kek_ids, ARRAY[]::text[]) || kek_id,
            previous_created_at = COALESCE(previous_created_at, ARRAY[]::timestamptz[]) || COALESCE(version_created_at, created_at),
            key_version = $5 + 1, wrapped_key = $6, kek_id = $7, wrap_algorithm = $8, version_created_at = $9
          WHERE subject_id = $1 AND data_class = $2 AND purpose = $3 AND dek_id = $4 AND key_version = $5
          """);
      update.Parameters.AddRange(new NpgsqlParameter[] {
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = row.Stored.Subject },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = row.Stored.DataClass },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = row.Stored.Purpose ?? string.Empty },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = row.DekId },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = row.Version },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bytea, Value = wrapped },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.KeyId },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = Wrapper.WrapAlgorithm },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = now },
        });
      await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    // Read back what is current: a concurrent rotation's version wins over this one's, and is as new.
    var rotated = await GetKeyVersionsAsync([.. rows.Select(r => new SubjectKeyRef(r.Subject, r.Stored.DataClass, r.Stored.Purpose))], cancellationToken)
      .ConfigureAwait(false);
    return rotated.ToDictionary(static pair => pair.Key, static pair => pair.Value[^1]);
  }

  /// <inheritdoc />
  /// <remarks>
  /// Each key's row is changed only if its earlier versions are still the ones read, so a concurrent rotation or retirement
  /// is never undone; a key destroyed meanwhile is skipped.
  /// </remarks>
  public async ValueTask<IReadOnlyList<SubjectKeyVersion>> RetireVersionsAsync(
      IReadOnlyCollection<SubjectKeyVersion> versions, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(versions);
    var identity = await IdentityAsync(cancellationToken).ConfigureAwait(false);
    var asked = versions.Distinct().GroupBy(static v => v.Key).ToDictionary(static g => g.Key, static g => g.Select(static v => v.Version).ToHashSet());
    List<(SubjectKeyRef Stored, SubjectKeyRef Key, int[] Previous, byte[][] Wrapped, string[] KekIds, DateTime[] Created)> rows = [];
    await using (var read = _dataSource.CreateWhizbangCommand($"""
      SELECT t.subject_id, t.data_class, t.purpose, t.sealed_subject, t.previous_versions, t.previous_wrapped, t.previous_kek_ids, t.previous_created_at
      FROM {_table} t
      JOIN unnest($1::uuid[], $2::text[], $3::text[]) AS r(subject_id, data_class, purpose)
        ON t.subject_id = r.subject_id AND t.data_class = r.data_class AND t.purpose = r.purpose
      WHERE t.previous_versions IS NOT NULL
      """)) {
      _addRefs(read, [.. asked.Keys.SelectMany(r => identity.Candidates(r.Subject).Select(c => new SubjectKeyRef(c, r.DataClass, r.Purpose)))]);
      await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        rows.Add((new SubjectKeyRef(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)), _reference(reader, identity, 3),
          (int[])reader[4], (byte[][])reader[5], (string[])reader[6], (DateTime[])reader[7]));
      }
    }
    List<SubjectKeyVersion> removed = [];
    foreach (var row in rows) {
      var retire = asked[row.Key];
      var keep = Enumerable.Range(0, row.Previous.Length).Where(i => !retire.Contains(row.Previous[i])).ToArray();
      if (keep.Length == row.Previous.Length) {
        continue;
      }
      removed.AddRange(row.Previous.Where(retire.Contains).Select(v => new SubjectKeyVersion(row.Key, v)));
      if (dryRun) {
        continue;
      }
      await using var update = _dataSource.CreateWhizbangCommand($"""
        UPDATE {_table} SET previous_versions = $5, previous_wrapped = $6, previous_kek_ids = $7, previous_created_at = $8
        WHERE subject_id = $1 AND data_class = $2 AND purpose = $3 AND previous_versions = $4
        """);
      update.Parameters.AddRange(new NpgsqlParameter[] {
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = row.Stored.Subject },
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = row.Stored.DataClass },
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = row.Stored.Purpose ?? string.Empty },
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = row.Previous },
          // No earlier version left: NULL, as a key never rotated.
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = keep.Length == 0 ? DBNull.Value : keep.Select(i => row.Previous[i]).ToArray() },
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = keep.Length == 0 ? DBNull.Value : keep.Select(i => row.Wrapped[i]).ToArray() },
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = keep.Length == 0 ? DBNull.Value : keep.Select(i => row.KekIds[i]).ToArray() },
          new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, Value = keep.Length == 0 ? DBNull.Value : keep.Select(i => row.Created[i]).ToArray() },
      });
      await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return removed;
  }

  // The columns every version of a key is read from: the current one and the earlier ones kept on its row.
  private const string VERSION_COLUMNS = "t.subject_id, t.data_class, t.purpose, t.dek_id, t.key_version, t.wrapped_key, t.kek_id, t.sealed_subject, "
    + "COALESCE(t.version_created_at, t.created_at), t.previous_versions, t.previous_wrapped, t.previous_kek_ids, t.previous_created_at";

  // Every version of each key the command reads (VERSION_COLUMNS), oldest first, each dated when it became current.
  private async Task<Dictionary<SubjectKeyRef, List<SubjectKey>>> _readVersionsAsync(WhizbangNpgsqlCommand command, SubjectIdentity identity,
      CancellationToken cancellationToken) {
    List<(SubjectKeyRef Reference, Guid DekId, (int Version, byte[] Wrapped, string KekId, DateTime Created)[] Versions)> rows = [];
    await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var previous = OrNull<int[]>(reader, 9) ?? [];
        var wrapped = OrNull<byte[][]>(reader, 10);
        var kekIds = OrNull<string[]>(reader, 11);
        var created = OrNull<DateTime[]>(reader, 12);
        rows.Add((_reference(reader, identity, 7), reader.GetGuid(3), [
          .. previous.Select((version, i) => (version, wrapped![i], kekIds![i], created![i])),
          (reader.GetInt32(4), (byte[])reader[5], reader.GetString(6), reader.GetDateTime(8))]));
      }
    }
    var keys = new Dictionary<SubjectKeyRef, List<SubjectKey>>(rows.Count);
    foreach (var (reference, dekId, versions) in rows) {
      List<SubjectKey> held = [];
      foreach (var (version, wrapped, kekId, created) in versions) {
        var material = await Wrapper.UnwrapAsync(wrapped, kekId, _associatedData(reference, dekId, version), cancellationToken).ConfigureAwait(false);
        held.Add(new SubjectKey(dekId, version, material) { CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc)) });
      }
      keys[reference] = held;
    }
    return keys;
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

  private const string SELECTOR_FILTER =
    "($1::uuid[] IS NULL OR subject_id = ANY($1)) AND ($2::text[] IS NULL OR data_class = ANY($2)) "
    + "AND ($3::text[] IS NULL OR purpose = ANY($3)) AND ($4::timestamptz IS NULL OR created_at < $4)";

  /// <summary>
  /// The subject ids <paramref name="stored"/> stand for (#3065): each sealed id revealed, each identity with none taken as
  /// itself. Shared with the central service's destroy audit, which reads the feed's entries.
  /// </summary>
  internal static Guid[] RevealAll(SubjectIdentity identity, Guid[] stored, byte[]?[]? sealedSubjects) =>
    [.. stored.Select((subject, i) => identity.Reveal(subject, sealedSubjects?[i]))];

  // A selector's subject ids as the feed keeps them: sealed while ids are pseudonymized, else as themselves.
  private static (Guid[]? Subjects, byte[]?[]? Sealed) _sealSelector(SubjectKeySelector selector, SubjectIdentity identity) {
    if (selector.Subjects is not { } subjects) {
      return (null, null);
    }
    return identity.PepperId is null ? ([.. subjects], null) : (null, [.. subjects.Select(identity.Seal)]);
  }

  private static Guid[]? _selectorSubjects(SubjectIdentity identity, Guid[]? subjects, byte[]?[]? sealedSubjects) =>
    sealedSubjects is null ? subjects : [.. sealedSubjects.Select(s => identity.Reveal(Guid.Empty, s))];

  private static void _addSelector(WhizbangNpgsqlCommand command, SubjectKeySelector selector, SubjectIdentity identity) {
    // #3065: a subject matches its rows in either form, so a destroy reaches a row whether or not it is converted yet.
    command.Parameters.Add(new NpgsqlParameter {
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
      Value = selector.Subjects?.SelectMany(identity.Candidates).ToArray() ?? (object)DBNull.Value,
    });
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

  private async Task<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> _readKeysAsync(WhizbangNpgsqlCommand command, SubjectIdentity identity,
      CancellationToken cancellationToken) {
    List<(SubjectKeyRef Reference, Guid DekId, int Version, byte[] Wrapped, string KekId)> rows = [];
    await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        rows.Add((_reference(reader, identity, 7), reader.GetGuid(3), reader.GetInt32(4), (byte[])reader[5], reader.GetString(6)));
      }
    }
    var keys = new Dictionary<SubjectKeyRef, SubjectKey>(rows.Count);
    foreach (var (reference, dekId, version, wrapped, kekId) in rows) {
      var material = await Wrapper.UnwrapAsync(wrapped, kekId, _associatedData(reference, dekId, version), cancellationToken)
        .ConfigureAwait(false);
      keys[reference] = new SubjectKey(dekId, version, material);
    }
    return keys;
  }

  private static async Task<IReadOnlyList<SubjectKeyRef>> _readRefsAsync(WhizbangNpgsqlCommand command, SubjectIdentity identity,
      CancellationToken cancellationToken) {
    List<SubjectKeyRef> refs = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      refs.Add(_reference(reader, identity, 3));
    }
    return refs;
  }

  // The row's subject: its sealed id revealed when it has one (#3065), else its identity.
  private static SubjectKeyRef _reference(NpgsqlDataReader reader, SubjectIdentity identity, int sealedColumn) =>
    new(identity.Reveal(reader.GetGuid(0), OrNull<byte[]>(reader, sealedColumn)), reader.GetString(1), reader.GetString(2));

  // A column's value, or null for SQL NULL. Shared with the central service's destroy audit.
  internal static T? OrNull<T>(NpgsqlDataReader reader, int column) where T : class => reader.IsDBNull(column) ? null : (T)reader[column];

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

/// <summary>
/// A key encryption key that keys in the key database are still wrapped under is not configured (#3089): it was retired
/// before the re-wrap moved every key off it, so those keys cannot be read. The store does not start; configure the key
/// again (as a retired key encryption key), run the re-wrap until its status shows no key under it, then retire it.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#rotating-the-key-encryption-key</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresKeyEncryptionKeyRotationTests.cs</tests>
public sealed class SubjectKeyEncryptionKeyRetiredException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public SubjectKeyEncryptionKeyRetiredException() {
  }

  /// <summary>Creates the exception with what was found.</summary>
  /// <param name="message">What was found.</param>
  public SubjectKeyEncryptionKeyRetiredException(string message) : base(message) {
  }

  /// <summary>Creates the exception with what was found and its cause.</summary>
  /// <param name="message">What was found.</param>
  /// <param name="innerException">The cause.</param>
  public SubjectKeyEncryptionKeyRetiredException(string message, Exception innerException) : base(message, innerException) {
  }

  /// <summary>Creates the exception naming the key encryption key and how many keys it still wraps.</summary>
  /// <param name="keyEncryptionKeyId">The key encryption key no configured key matches.</param>
  /// <param name="keys">How many keys are wrapped under it.</param>
  /// <param name="innerException">Why the probe failed.</param>
  public SubjectKeyEncryptionKeyRetiredException(string keyEncryptionKeyId, long keys, Exception? innerException)
    : base($"{keys} key(s) in the subject key database are wrapped under the key encryption key '{keyEncryptionKeyId}', which is not "
      + $"configured, so they cannot be read. Configure it again under {SubjectKeyDatabaseOptions.SECTION}:RetiredKeyEncryptionKeys, run "
      + "the re-wrap until its status shows no key under it, and only then retire it.", innerException) {
    KeyEncryptionKeyId = keyEncryptionKeyId;
    Keys = keys;
  }

  /// <summary>The key encryption key no configured key matches.</summary>
  public string? KeyEncryptionKeyId { get; }

  /// <summary>How many keys are wrapped under it.</summary>
  public long Keys { get; }
}
