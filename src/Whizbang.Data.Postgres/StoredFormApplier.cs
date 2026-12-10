// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The versions a stored-form conversion records as having applied it (#2131): the library version and the
/// application version as the instance records it.
/// </summary>
/// <remarks>
/// <para>
/// The rollback gate counts a conversion a newer version applied like any other change applied since an older one, so
/// every conversion that converts rows records who did: the stored-form migrations and the declared-key pass in
/// <c>wh_stored_form_migrations</c>, the canonical temporal rewrite in <c>wh_perspective_forms</c> (migration 385). A pass
/// that converts nothing keeps what is recorded.
/// </para>
/// <para>
/// The schema initializer sets it once, for its whole start (<see cref="ScopeTo"/>), so no conversion has to be handed
/// it: the rewrite phase carries it to every statement it runs as transaction settings
/// (<see cref="LIBRARY_SETTING"/>, <see cref="APPLICATION_SETTING"/>), and the declared-key pass reads it here. Outside
/// any scope a conversion records nobody, which never stands an instance down.
/// </para>
/// </remarks>
/// <param name="LibraryVersion">The library version.</param>
/// <param name="ApplicationVersion">The application version, as recorded (<c>unknown</c> when nobody knows it).</param>
/// <docs>operations/startup/rolling-upgrades#the-rollback-gate</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredFormApplierTests.cs</tests>
public sealed record StoredFormApplier(string LibraryVersion, string ApplicationVersion) {
  /// <summary>The transaction setting the rewrite phase carries the library version in.</summary>
  public const string LIBRARY_SETTING = "whizbang.applied_library_version";

  /// <summary>The transaction setting the rewrite phase carries the application version in.</summary>
  public const string APPLICATION_SETTING = "whizbang.applied_application_version";

  /// <summary>
  /// The transaction setting the rewrite phase carries each statement's content hash in (#2553): what a conversion
  /// records it applied, which the rollback gate compares with what this build declares under the same name.
  /// </summary>
  public const string CONTENT_SETTING = "whizbang.applied_content_hash";

  private static readonly AsyncLocal<StoredFormApplier?> _current = new();

  /// <summary>
  /// The content hash a conversion records (#2553): the SHA-256 of the statement that applies it, or of the description
  /// of what a check declares, as lower-case hex.
  /// </summary>
  /// <param name="text">The statement or description.</param>
  /// <returns>The hash.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredFormApplierTests.cs:EveryConversion_RecordsWhatItApplied_AsTheHashOfItsStatementAsync</tests>
  public static string ContentHash(string text) {
    ArgumentNullException.ThrowIfNull(text);
    return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
  }

  /// <summary>Who this flow of startup records as applying a conversion; null outside any scope.</summary>
  public static StoredFormApplier? Current => _current.Value;

  /// <summary>
  /// Records <paramref name="applier"/> as the applier of every conversion in this flow until the returned scope is
  /// disposed, then whoever was recorded before.
  /// </summary>
  /// <param name="applier">The versions to record.</param>
  /// <returns>The scope.</returns>
  /// <remarks>Called from the initializer's own body, not from an async method, so it reaches every phase it then
  /// awaits.</remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredFormApplierTests.cs:ScopeTo_RestoresTheApplierBefore_AndRefusesNoneAsync</tests>
  public static IDisposable ScopeTo(StoredFormApplier applier) {
    ArgumentNullException.ThrowIfNull(applier);
    var previous = _current.Value;
    _current.Value = applier;
    return new Scope(previous);
  }

  /// <summary>
  /// The PL/pgSQL statement a conversion runs when it applied something: records the applier the rewrite phase
  /// carried on <paramref name="journal"/>'s row where <paramref name="keyColumn"/> is <paramref name="keyLiteral"/>,
  /// and what it applied (#2553, the statement's content hash). Nothing on a journal older than 385, and no hash on one
  /// older than 568: the hash is written dynamically, so a statement planned against an older journal still runs.
  /// </summary>
  /// <param name="journal">The journal, schema-qualified.</param>
  /// <param name="keyColumn">Its key column.</param>
  /// <param name="keyLiteral">The key, as a SQL literal.</param>
  /// <param name="indent">The leading spaces of each line.</param>
  /// <returns>The statement.</returns>
  internal static string RecordSql(string journal, string keyColumn, string keyLiteral, string indent) =>
    $"""
    {indent}IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass({SqlText.Literal(journal)})
    {indent}           AND attname = 'applied_library_version' AND NOT attisdropped) THEN
    {indent}  UPDATE {journal} SET applied_library_version = nullif(current_setting('{LIBRARY_SETTING}', true), ''),
    {indent}    applied_application_version = nullif(current_setting('{APPLICATION_SETTING}', true), '')
    {indent}  WHERE {keyColumn} = {keyLiteral};
    {indent}  IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass({SqlText.Literal(journal)})
    {indent}             AND attname = 'content_hash' AND NOT attisdropped) THEN
    {indent}    EXECUTE format('UPDATE %s SET content_hash = $1 WHERE %I = $2', {SqlText.Literal(journal)}, {SqlText.Literal(keyColumn)})
    {indent}      USING nullif(current_setting('{CONTENT_SETTING}', true), ''), {keyLiteral};
    {indent}  END IF;
    {indent}END IF;

    """;

  /// <summary>
  /// Carries <paramref name="applier"/> to every conversion in <paramref name="transaction"/>, as the transaction settings
  /// <see cref="RecordSql"/> reads. Null records nobody.
  /// </summary>
  /// <param name="connection">The connection the transaction is on.</param>
  /// <param name="transaction">The transaction the conversions run in.</param>
  /// <param name="applier">Who applies them.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  internal static async Task StampAsync(
      Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, StoredFormApplier? applier,
      CancellationToken cancellationToken) {
    await using var stamp = new WhizbangNpgsqlCommand(
      $"SELECT set_config('{LIBRARY_SETTING}', $1, true), set_config('{APPLICATION_SETTING}', $2, true)",
      connection, transaction);
    stamp.Parameters.AddWithValue(applier?.LibraryVersion ?? string.Empty);
    stamp.Parameters.AddWithValue(applier?.ApplicationVersion ?? string.Empty);
    await stamp.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Restores the applier recorded before.</summary>
  private sealed class Scope(StoredFormApplier? previous) : IDisposable {
    public void Dispose() => _current.Value = previous;
  }
}
