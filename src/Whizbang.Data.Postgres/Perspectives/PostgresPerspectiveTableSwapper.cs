// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>
/// The PostgreSQL <see cref="IPerspectiveTableSwapper"/>, shared by the EF Core and Dapper drivers.
/// </summary>
/// <remarks>
/// <para>
/// The shadow table is <c>CREATE TABLE … (LIKE live INCLUDING ALL)</c>: the same columns, defaults, constraints
/// and indexes, which the replay's upsert needs. <c>LIKE</c> copies no storage parameters, so the shadow is then given
/// the live table's own (its fillfactor and autovacuum settings, and its TOAST relation's) before the replay writes a
/// page: the rebuilt table is filled at the fillfactor the live one declares (#2299). The swap runs in one transaction on a connection of its own. It
/// takes <c>EXCLUSIVE</c> on the live table, which stops writers and lets readers through, runs the final
/// catch-up, then takes <c>ACCESS EXCLUSIVE</c> on both tables and renames: the live table to
/// <see cref="PreviousName"/> (or drops it), the shadow table to the live name, and each index to the name the live
/// table's matching index had, so the schema pass that creates indexes by name finds them in place. A writer that
/// was waiting continues against the new table once the transaction commits, because PostgreSQL resolves a
/// relation's name again after a lock wait.
/// </para>
/// <para>
/// Every lock wait in the swap is bounded by the swap's lock timeout; a swap that times out rolls back and the
/// live table is left as it was. The installed table is then analyzed, outside the swap's transaction.
/// </para>
/// </remarks>
/// <param name="openConnection">Opens a connection of the swapper's own; the swapper disposes it.</param>
/// <param name="schema">The schema the perspective tables are in, or null for the connection's search path.</param>
/// <docs>fundamentals/perspectives/rebuild#blue-green</docs>
/// <docs>fundamentals/perspectives/rebuild#blue-green-storage-settings</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/PostgresPerspectiveTableSwapperTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/JsonbColumnStorageIntegrationTests.cs:ABlueGreenSwap_KeepsTheDeclaredStorageSettingsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/JsonbColumnStorageIntegrationTests.cs:ABlueGreenSwap_OfAManuallyManagedTable_KeepsItsLiveSettingsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/BlueGreenRebuildIntegrationTests.cs</tests>
[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
  Justification = "Only quoted identifiers are interpolated: table and index names from the perspective registry and pg_catalog. Values are parameters.")]
[SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only quoted identifiers are interpolated: table and index names from the perspective registry and pg_catalog. Values are parameters.")]
public sealed partial class PostgresPerspectiveTableSwapper(
    Func<CancellationToken, Task<NpgsqlConnection>> openConnection, string? schema) : IPerspectiveTableSwapper {

  private const string SHADOW_SUFFIX = "_bg";
  private const string PREVIOUS_SUFFIX = "_bg_old";
  private const int MAX_IDENTIFIER_LENGTH = 63;

  private readonly Func<CancellationToken, Task<NpgsqlConnection>> _openConnection =
    openConnection ?? throw new ArgumentNullException(nameof(openConnection));

  /// <summary>The name of the shadow table a rebuild of <paramref name="table"/> builds.</summary>
  public static string ShadowName(string table) => _suffixed(table, SHADOW_SUFFIX);

  /// <summary>The name a replaced table, or one of its indexes, is kept under.</summary>
  public static string PreviousName(string name) => _suffixed(name, PREVIOUS_SUFFIX);

  /// <inheritdoc />
  public async Task<string?> FindTableAsync(string modelTypeName, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(modelTypeName);

    // Two renderings of one name reach this method. The schema pass writes the registry key in CLR
    // form, with '+' before a nested type; the runner registry reports a model as the generated
    // fully-qualified form, 'global::'-prefixed and dotted throughout. Neither side is wrong, so the
    // match is made on the dotted normalization of both, which is the same reconciliation
    // CollectiveReplayApplier already makes for the same pair of forms. The exact comparison stays
    // first so a caller holding the registry key still hits the index.
    var key = modelTypeName.StartsWith("global::", StringComparison.Ordinal)
      ? modelTypeName["global::".Length..]
      : modelTypeName;

    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      $"SELECT table_name FROM {PgIdentifier.Qualify(schema, "wh_perspective_registry")} " +
      "WHERE clr_type_name = @name OR replace(clr_type_name, '+', '.') = @dotted LIMIT 1", conn);
    cmd.Parameters.AddWithValue("name", key);
    cmd.Parameters.AddWithValue("dotted", key.Replace('+', '.'));
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
  }

  /// <inheritdoc />
  public async Task<string> CreateShadowAsync(string liveTable, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(liveTable);
    var shadow = ShadowName(liveTable);
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await _executeAsync(conn, tx,
      $"DROP TABLE IF EXISTS {_table(shadow)}; CREATE TABLE {_table(shadow)} (LIKE {_table(liveTable)} INCLUDING ALL);",
      cancellationToken).ConfigureAwait(false);
    // LIKE copies no storage parameters (#2299). The shadow takes the live table's own before the replay writes a page,
    // so the rebuilt table is filled at the live fillfactor. What is live is copied, not what the model declares, so a
    // table an operator manages by hand keeps the values it holds.
    await using (var copy = new WhizbangNpgsqlCommand(COPY_STORAGE_SETTINGS, conn, tx)) {
      copy.Parameters.AddWithValue("live", _table(liveTable));
      copy.Parameters.AddWithValue(nameof(shadow), _table(shadow));
      if (await copy.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string alter) {
        await _executeAsync(conn, tx, alter, cancellationToken).ConfigureAwait(false);
      }
    }
    // LIKE copies neither foreign keys nor triggers. A shared vector field's (#2629) are given to the shadow, so the
    // replay shares its vectors as the live table does and every reference it writes is checked.
    await _executeAsync(conn, tx, $"SELECT {PgIdentifier.Qualify(schema, "wh_attach_shared_vectors")}(@live, @shadow)",
      cancellationToken, ("live", liveTable), (nameof(shadow), shadow)).ConfigureAwait(false);
    // #2980: a protected read model's shadow records its subjects from its first row, as the live table does, so the
    // table swapped in is its own erasure locator; the same change the startup step makes, from the same place.
    if (DataProtection.PerspectiveSubjectIds.ArgumentsForTable(liveTable) is { } arguments) {
      await DataProtection.PerspectiveSubjectIds.ApplyAsync(conn, tx, PgIdentifier.QualifyPrefix(schema), shadow, liveTable, arguments,
        cancellationToken).ConfigureAwait(false);
    }
    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    return shadow;
  }

  /// <summary>
  /// The <c>ALTER TABLE shadow SET (…)</c> that gives the shadow the live table's storage parameters and its TOAST
  /// relation's (prefixed <c>toast.</c>), or null when the live table holds none. PostgreSQL builds it with
  /// <c>format</c>: each option name is quoted as an identifier and each value as a literal, and the table names are
  /// resolved through <c>regclass</c>, so nothing read from the catalog reaches the statement unquoted.
  /// </summary>
  private const string COPY_STORAGE_SETTINGS = """
    SELECT 'ALTER TABLE ' || @shadow::regclass::text || ' SET (' || string_agg(
             format('%s%I = %L', o.prefix, split_part(o.option, '=', 1), substr(o.option, strpos(o.option, '=') + 1)),
             ', ' ORDER BY o.prefix, o.position) || ')'
    FROM pg_class c
    LEFT JOIN pg_class t ON t.oid = c.reltoastrelid
    CROSS JOIN LATERAL (
      SELECT '' AS prefix, u.option, u.position FROM unnest(c.reloptions) WITH ORDINALITY u(option, position)
      UNION ALL
      SELECT 'toast.', u.option, u.position FROM unnest(t.reloptions) WITH ORDINALITY u(option, position)
    ) o
    WHERE c.oid = @live::regclass
    HAVING count(*) > 0
    """;

  /// <inheritdoc />
  public async Task DeleteRowsAsync(string table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    ArgumentNullException.ThrowIfNull(ids);
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand($"DELETE FROM {_table(table)} WHERE id = ANY(@ids)", conn);
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <remarks>
  /// One transaction: the target's rows for the ids are deleted and the source's inserted, over the target's own columns,
  /// so a column the shadow lacks is never asked for. Run inside a blue-green swap, the live table is closed to writers
  /// and open to this read.
  /// </remarks>
  public async Task CopyRowsAsync(string fromTable, string toTable, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(fromTable);
    ArgumentException.ThrowIfNullOrWhiteSpace(toTable);
    ArgumentNullException.ThrowIfNull(ids);
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    var columns = new List<string>();
    await using (var read = new WhizbangNpgsqlCommand(
      "SELECT a.attname FROM pg_attribute a WHERE a.attrelid = to_regclass(@t) AND a.attnum > 0 AND NOT a.attisdropped " +
      "AND a.attgenerated = '' ORDER BY a.attnum", conn)) {
      read.Parameters.AddWithValue("t", _table(toTable));
      await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        columns.Add(PgIdentifier.Quote(reader.GetString(0)));
      }
    }
    var list = string.Join(", ", columns);
    await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await _executeAsync(conn, tx, $"DELETE FROM {_table(toTable)} WHERE id = ANY(@ids)", cancellationToken, ("ids", ids.ToArray()))
      .ConfigureAwait(false);
    await _executeAsync(conn, tx, $"INSERT INTO {_table(toTable)} ({list}) SELECT {list} FROM {_table(fromTable)} WHERE id = ANY(@ids)",
      cancellationToken, ("ids", ids.ToArray())).ConfigureAwait(false);
    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task DropAsync(string table, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand($"DROP TABLE IF EXISTS {_table(table)}", conn);
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<string?> SwapAsync(
      PerspectiveTableSwap swap, Func<CancellationToken, Task> underWriteLock, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(swap);
    ArgumentNullException.ThrowIfNull(underWriteLock);
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

    var timeoutMs = ((long)swap.LockTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
    await _executeAsync(conn, tx, "SELECT set_config('lock_timeout', @ms, true)", cancellationToken, ("ms", timeoutMs)).ConfigureAwait(false);
    // Writers wait from here; readers do not.
    await _executeAsync(conn, tx, $"LOCK TABLE {_table(swap.LiveTable)} IN EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);

    await underWriteLock(cancellationToken).ConfigureAwait(false);

    await _executeAsync(conn, tx,
      $"LOCK TABLE {_table(swap.LiveTable)}, {_table(swap.ShadowTable)} IN ACCESS EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);
    await _copyOwnerAndGrantsAsync(conn, tx, swap, cancellationToken).ConfigureAwait(false);
    var (liveIndexes, renames) = await _indexesAsync(conn, tx, swap, cancellationToken).ConfigureAwait(false);

    // A shared vector field's read view (#2629) reads the live table, so it goes before the table is dropped or renamed
    // and is defined again over the table swapped in.
    await _executeAsync(conn, tx, $"SELECT {PgIdentifier.Qualify(schema, "wh_drop_shared_vector_view")}(@live)",
      cancellationToken, ("live", swap.LiveTable)).ConfigureAwait(false);
    string? previous = null;
    if (swap.KeepPrevious) {
      previous = PreviousName(swap.LiveTable);
      await _executeAsync(conn, tx, $"DROP TABLE IF EXISTS {_table(previous)}", cancellationToken).ConfigureAwait(false);
      // Every name moves with the previous table, so an index created on the live table while the rebuild ran
      // (and so missing from the shadow) leaves its name free for the schema pass to create it on the new table.
      foreach (var live in liveIndexes) {
        await _executeAsync(conn, tx, $"ALTER INDEX {_table(live)} RENAME TO {PgIdentifier.Quote(PreviousName(live))}", cancellationToken).ConfigureAwait(false);
      }
      await _executeAsync(conn, tx, $"ALTER TABLE {_table(swap.LiveTable)} RENAME TO {PgIdentifier.Quote(previous)}", cancellationToken).ConfigureAwait(false);
      // #3358: recorded in the swap's own transaction, by the table's identity, so maintenance can tell it from any other
      // table of that name and knows since when it is kept.
      await _executeAsync(conn, tx, _recordKept, cancellationToken,
        ("name", previous), ("table", _table(previous)), ("live", swap.LiveTable), ("by", RECORDED_BY_SWAP), ("proven", true), ("note", DBNull.Value))
        .ConfigureAwait(false);
    } else {
      await _executeAsync(conn, tx, $"DROP TABLE {_table(swap.LiveTable)}", cancellationToken).ConfigureAwait(false);
    }
    foreach (var (live, shadow) in renames) {
      await _executeAsync(conn, tx, $"ALTER INDEX {_table(shadow)} RENAME TO {PgIdentifier.Quote(live)}", cancellationToken).ConfigureAwait(false);
    }
    await _executeAsync(conn, tx, $"ALTER TABLE {_table(swap.ShadowTable)} RENAME TO {PgIdentifier.Quote(swap.LiveTable)}", cancellationToken).ConfigureAwait(false);
    await _executeAsync(conn, tx, $"SELECT {PgIdentifier.Qualify(schema, "wh_define_shared_vector_view")}(@live)",
      cancellationToken, ("live", swap.LiveTable)).ConfigureAwait(false);

    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

    // A table just created reads as never analyzed: the planner guesses its size, and a rewrite's re-measure divides by
    // a row count it does not have (#2301). ANALYZE samples it, outside the swap's transaction and its locks.
    await using (var analyze = new WhizbangNpgsqlCommand($"ANALYZE {_table(swap.LiveTable)}", conn)) {
      await analyze.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return previous;
  }

  /// <inheritdoc />
  /// <remarks>Every perspective the registry records as writing the table; one is the answer, none or several is null.</remarks>
  public async Task<string?> FindPerspectiveAsync(string table, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT CASE WHEN count(DISTINCT p.name) = 1 THEN min(p.name) END " +
      $"FROM {PgIdentifier.Qualify(schema, "wh_perspective_registry")} r CROSS JOIN LATERAL unnest(r.perspective_names) p(name) " +
      "WHERE r.table_name = @table", conn);
    cmd.Parameters.AddWithValue(nameof(table), table);
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
  }

  /// <inheritdoc />
  /// <remarks>
  /// An index is deferred when nothing but lookups depends on it: not a primary key, not unique, and backing no
  /// constraint. Each is dropped and its <c>pg_get_indexdef</c> returned, in one transaction.
  /// </remarks>
  public async Task<IReadOnlyList<string>> DeferIndexesAsync(string shadowTable, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(shadowTable);
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    var deferred = new List<(string Name, string Definition)>();
    await using (var cmd = new WhizbangNpgsqlCommand(DEFERRABLE_INDEXES, conn, tx)) {
      cmd.Parameters.AddWithValue("table", _table(shadowTable));
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        deferred.Add((reader.GetString(0), reader.GetString(1)));
      }
    }
    foreach (var (name, _) in deferred) {
      await _executeAsync(conn, tx, $"DROP INDEX {_table(name)}", cancellationToken).ConfigureAwait(false);
    }
    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    return [.. deferred.Select(d => d.Definition)];
  }

  /// <summary>The shadow's indexes a staging load can build after it writes: no key, no uniqueness, no constraint.</summary>
  private const string DEFERRABLE_INDEXES = """
    SELECT i.relname, pg_get_indexdef(i.oid)
    FROM pg_index x
    JOIN pg_class i ON i.oid = x.indexrelid
    WHERE x.indrelid = @table::regclass AND NOT x.indisprimary AND NOT x.indisunique
      AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conindid = x.indexrelid)
    ORDER BY i.relname
    """;

  /// <inheritdoc />
  /// <remarks>Each statement is the <c>pg_get_indexdef</c> of an index <see cref="DeferIndexesAsync"/> dropped, run as it was read.</remarks>
  public async Task BuildDeferredIndexesAsync(string shadowTable, IReadOnlyList<string> definitions, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(shadowTable);
    ArgumentNullException.ThrowIfNull(definitions);
    if (definitions.Count == 0) {
      return;
    }
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    foreach (var definition in definitions) {
      await using var cmd = new WhizbangNpgsqlCommand(definition, conn);
      await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Gives the shadow table the live table's owner and exactly its grants (#2248): <c>LIKE … INCLUDING ALL</c> copies
  /// neither, so before this the installed table belonged to the role that ran the rebuild and every grant on the live
  /// table was lost. Runs under the swap's locks, so a grant made while the rebuild ran is carried too.
  /// </summary>
  private async Task _copyOwnerAndGrantsAsync(
      NpgsqlConnection conn, NpgsqlTransaction tx, PerspectiveTableSwap swap, CancellationToken cancellationToken) {
    var statements = new List<string>();
    await using (var cmd = new WhizbangNpgsqlCommand(OWNER_AND_GRANTS, conn, tx)) {
      cmd.Parameters.AddWithValue("live", _table(swap.LiveTable));
      cmd.Parameters.AddWithValue("shadow", _table(swap.ShadowTable));
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        statements.Add(reader.GetString(0));
      }
    }
    foreach (var statement in statements) {
      await _executeAsync(conn, tx, statement, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// The statements that make the shadow's owner and grants the live table's, in order: the owner when it differs, every
  /// grant the shadow holds revoked, then every grant the live table holds made. PostgreSQL builds them with
  /// <c>format</c>, quoting each role as an identifier and naming each table through <c>regclass</c>.
  /// </summary>
  private const string OWNER_AND_GRANTS = """
    WITH l AS (SELECT oid, relowner, relacl FROM pg_class WHERE oid = @live::regclass),
         s AS (SELECT oid, relowner, relacl FROM pg_class WHERE oid = @shadow::regclass)
    SELECT stmt FROM (
      SELECT 1 AS step, format('ALTER TABLE %s OWNER TO %I', s.oid::regclass, pg_get_userbyid(l.relowner)) AS stmt
      FROM l, s WHERE l.relowner <> s.relowner
      UNION ALL
      SELECT DISTINCT 2, format('REVOKE ALL ON %s FROM %s', s.oid::regclass,
        CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(a.grantee)) END)
      FROM s CROSS JOIN LATERAL aclexplode(s.relacl) a WHERE a.grantee <> s.relowner
      UNION ALL
      SELECT 3, format('GRANT %s ON %s TO %s%s', a.privilege_type, s.oid::regclass,
        CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(a.grantee)) END,
        CASE WHEN a.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END)
      FROM l CROSS JOIN s CROSS JOIN LATERAL aclexplode(l.relacl) a WHERE a.grantee <> l.relowner
    ) g ORDER BY step, stmt
    """;

  /// <summary>
  /// The live table's indexes, and each paired with the shadow index <c>LIKE … INCLUDING ALL</c> copied from it: the
  /// same uniqueness and the same definition after its name and table. The shadow index takes the live index's name.
  /// </summary>
  private async Task<(List<string> LiveIndexes, List<(string Live, string Shadow)> Renames)> _indexesAsync(
      NpgsqlConnection conn, NpgsqlTransaction tx, PerspectiveTableSwap swap, CancellationToken cancellationToken) {
    await using var cmd = new WhizbangNpgsqlCommand("""
      SELECT t.relname, i.relname, x.indisunique, substring(pg_get_indexdef(i.oid) from ' USING .*$')
      FROM pg_index x
      JOIN pg_class i ON i.oid = x.indexrelid
      JOIN pg_class t ON t.oid = x.indrelid
      JOIN pg_namespace n ON n.oid = t.relnamespace
      WHERE n.nspname = COALESCE(@schema, current_schema()) AND t.relname = ANY(@tables)
      ORDER BY i.relname
      """, conn, tx);
    cmd.Parameters.AddWithValue("schema", (object?)schema ?? DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text;
    cmd.Parameters.AddWithValue("tables", new[] { swap.LiveTable, swap.ShadowTable });
    var live = new List<(string Name, string Shape)>();
    var shadow = new List<(string Name, string Shape)>();
    await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var index = (reader.GetString(1), reader.GetBoolean(2) + reader.GetString(3));
        (reader.GetString(0) == swap.LiveTable ? live : shadow).Add(index);
      }
    }
    var renames = new List<(string Live, string Shadow)>(live.Count);
    foreach (var (name, shape) in live) {
      var match = shadow.FindIndex(s => s.Shape == shape);
      if (match >= 0) {
        renames.Add((name, shadow[match].Name));
        shadow.RemoveAt(match);
      }
    }
    return ([.. live.Select(l => l.Name)], renames);
  }

  private static async Task _executeAsync(
      NpgsqlConnection conn, NpgsqlTransaction tx, string sql, CancellationToken cancellationToken,
      params (string Name, object Value)[] parameters) {
    await using var cmd = new WhizbangNpgsqlCommand(sql, conn, tx);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private string _table(string name) => PgIdentifier.QualifyPrefix(schema) + PgIdentifier.Quote(name);

  /// <summary>
  /// <paramref name="name"/> with <paramref name="suffix"/>, inside PostgreSQL's 63-byte identifier limit: a name
  /// too long keeps its start and a hash of the whole, so two long names that share a start stay distinct.
  /// </summary>
  private static string _suffixed(string name, string suffix) {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    if (Encoding.UTF8.GetByteCount(name) + suffix.Length <= MAX_IDENTIFIER_LENGTH) {
      return name + suffix;
    }
    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
    var keep = MAX_IDENTIFIER_LENGTH - suffix.Length - hash.Length - 1;
    return name[..keep] + "_" + hash + suffix;
  }
}
