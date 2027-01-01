// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Data.Common;
using System.Globalization;

namespace Whizbang.Data.Dapper.Custom;

/// <summary>
/// One statement run as a plain ADO.NET command, cancellably, with values bound by name and rows read by column name:
/// how the Dapper base stores run their statements, so they need no run-time code generation and run under native AOT
/// (#3136, #3150).
/// </summary>
/// <remarks>
/// <para>
/// Dapper's runtime mapper builds code at run time, which native AOT cannot run. Dapper.AOT generates a call at build
/// time instead, but not one that is cancellable while its SQL is chosen at run time (the base stores' SQL is each
/// driver's), so those statements run here.
/// </para>
/// <para>
/// It binds what Dapper bound: a value is added only when the statement names it (<c>@Name</c>, compared ignoring case),
/// with the <see cref="DbType"/> Dapper gave its type, so a null still has a type. A row is read the way Dapper read it:
/// by column name, ignoring case, a missing column or a NULL leaving the member as it was.
/// </para>
/// <para>
/// Values are bound by their own <see cref="DbType"/>, as Dapper bound them, so each provider stores them in the form it
/// always did (Microsoft.Data.Sqlite writes an identifier and an instant as its own text forms). A driver whose
/// statements need its own command (the PostgreSQL driver's attributed one) hands it to
/// <see cref="On(DbCommand, string, IDbTransaction?)"/>.
/// </para>
/// </remarks>
/// <docs>extending/extensibility/custom-storage</docs>
/// <tests>tests/Whizbang.Data.Tests/DbStatementTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresStatementTests.cs</tests>
public sealed class DbStatement : IAsyncDisposable {
  private readonly DbCommand _command;

  private DbStatement(DbCommand command) => _command = command;

  /// <summary>A statement on a command <paramref name="connection"/> creates.</summary>
  /// <param name="connection">An open connection whose commands are <see cref="DbCommand"/>s.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="transaction">The transaction it runs in, if any (a <see cref="DbTransaction"/>).</param>
  /// <returns>The statement, with nothing bound.</returns>
  public static DbStatement On(IDbConnection connection, string sql, IDbTransaction? transaction = null) {
    ArgumentNullException.ThrowIfNull(connection);
    return On((DbCommand)connection.CreateCommand(), sql, transaction);
  }

  /// <summary>A statement on <paramref name="command"/>, which the statement owns and disposes.</summary>
  /// <param name="command">A new command, on an open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="transaction">The transaction it runs in, if any (a <see cref="DbTransaction"/>).</param>
  /// <returns>The statement, with nothing bound.</returns>
  public static DbStatement On(DbCommand command, string sql, IDbTransaction? transaction = null) {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(sql);
    command.CommandText = sql;
    command.Transaction = (DbTransaction?)transaction;
    return new DbStatement(command);
  }

  /// <summary>Binds an identifier.</summary>
  /// <param name="name">The parameter's name, without its <c>@</c>.</param>
  /// <param name="value">The value.</param>
  /// <returns>This statement.</returns>
  public DbStatement Bind(string name, Guid value) => Bind(name, (Guid?)value);

  /// <summary>Binds an identifier, or a NULL typed as one.</summary>
  /// <param name="name">The parameter's name, without its <c>@</c>.</param>
  /// <param name="value">The value.</param>
  /// <returns>This statement.</returns>
  public DbStatement Bind(string name, Guid? value) => _bind(name, DbType.Guid, value);

  /// <summary>Binds a 64-bit integer.</summary>
  /// <param name="name">The parameter's name, without its <c>@</c>.</param>
  /// <param name="value">The value.</param>
  /// <returns>This statement.</returns>
  public DbStatement Bind(string name, long value) => _bind(name, DbType.Int64, value);

  /// <summary>Binds a 32-bit integer.</summary>
  /// <param name="name">The parameter's name, without its <c>@</c>.</param>
  /// <param name="value">The value.</param>
  /// <returns>This statement.</returns>
  public DbStatement Bind(string name, int value) => _bind(name, DbType.Int32, value);

  /// <summary>Binds text, or a NULL typed as text.</summary>
  /// <param name="name">The parameter's name, without its <c>@</c>.</param>
  /// <param name="value">The value.</param>
  /// <returns>This statement.</returns>
  public DbStatement Bind(string name, string? value) => _bind(name, DbType.String, value);

  /// <summary>Binds an instant.</summary>
  /// <param name="name">The parameter's name, without its <c>@</c>.</param>
  /// <param name="value">The value.</param>
  /// <returns>This statement.</returns>
  public DbStatement Bind(string name, DateTimeOffset value) => _bind(name, DbType.DateTimeOffset, value);

  /// <summary>Runs the statement.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows it affected.</returns>
  public Task<int> ExecuteAsync(CancellationToken cancellationToken) => _command.ExecuteNonQueryAsync(cancellationToken);

  /// <summary>Runs the statement and reads its first column of its first row.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The value, or null when there is no row or the value is NULL.</returns>
  public async Task<object?> ScalarAsync(CancellationToken cancellationToken) =>
    await _command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is { } value and not DBNull ? value : null;

  /// <summary>Runs the statement and reads its first column of its first row as a 64-bit integer.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The value, or null when there is no row or the value is NULL.</returns>
  public async Task<long?> ScalarInt64Async(CancellationToken cancellationToken) =>
    await ScalarAsync(cancellationToken).ConfigureAwait(false) is { } value ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : null;

  /// <summary>Runs the statement and reads every row with <paramref name="read"/>, in order.</summary>
  /// <typeparam name="T">What a row is read as.</typeparam>
  /// <param name="read">Reads one row.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows.</returns>
  public async Task<List<T>> QueryAsync<T>(Func<DbStatementRow, T> read, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(read);
    await using var reader = await _command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var row = new DbStatementRow(reader);
    var rows = new List<T>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      rows.Add(read(row));
    }
    return rows;
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() => _command.DisposeAsync();

  private DbStatement _bind(string name, DbType type, object? value) {
    if (Names(_command.CommandText, name)) {
      var parameter = _command.CreateParameter();
      parameter.ParameterName = name;
      parameter.DbType = type;
      parameter.Value = value ?? DBNull.Value;
      _command.Parameters.Add(parameter);
    }
    return this;
  }

  /// <summary>
  /// Whether <paramref name="sql"/> names the parameter <c>@name</c>, ignoring case: an occurrence not followed by a
  /// letter, digit or underscore, so <c>@Id</c> is not named by <c>@Ids</c>. Dapper filters its arguments the same way.
  /// </summary>
  internal static bool Names(string sql, string name) {
    var token = "@" + name;
    for (var at = sql.IndexOf(token, StringComparison.OrdinalIgnoreCase); at >= 0;
         at = sql.IndexOf(token, at + 1, StringComparison.OrdinalIgnoreCase)) {
      var next = at + token.Length;
      if (next == sql.Length || !(char.IsLetterOrDigit(sql[next]) || sql[next] == '_')) {
        return true;
      }
    }
    return false;
  }
}

/// <summary>The current row of a <see cref="DbStatement"/>'s reader, read by column name ignoring case.</summary>
/// <docs>extending/extensibility/custom-storage</docs>
/// <tests>tests/Whizbang.Data.Tests/DbStatementTests.cs</tests>
public sealed class DbStatementRow {
  private readonly DbDataReader _reader;
  private readonly Dictionary<string, int> _ordinals = new(StringComparer.OrdinalIgnoreCase);

  internal DbStatementRow(DbDataReader reader) {
    _reader = reader;
    for (var i = 0; i < reader.FieldCount; i++) {
      _ordinals.TryAdd(reader.GetName(i), i);
    }
  }

  /// <summary>Whether the row has <paramref name="column"/> and its value is not NULL.</summary>
  private bool _value(string column, out int ordinal) =>
    _ordinals.TryGetValue(column, out ordinal) && !_reader.IsDBNull(ordinal);

  /// <summary>The first column, as text, or null when it is NULL.</summary>
  /// <returns>The value.</returns>
  public string? GetFirst() => _reader.IsDBNull(0) ? null : _reader.GetString(0);

  /// <summary>An identifier column (the provider's own, or text), or <paramref name="otherwise"/>.</summary>
  /// <param name="column">The column's name.</param>
  /// <param name="otherwise">The value when the row has no such column or it is NULL.</param>
  /// <returns>The value.</returns>
  public Guid? GetGuid(string column, Guid? otherwise = null) => _value(column, out var i) ? _reader.GetGuid(i) : otherwise;

  /// <summary>A text column, or <paramref name="otherwise"/>.</summary>
  /// <param name="column">The column's name.</param>
  /// <param name="otherwise">The value when the row has no such column or it is NULL.</param>
  /// <returns>The value.</returns>
  public string? GetString(string column, string? otherwise = null) => _value(column, out var i) ? _reader.GetString(i) : otherwise;

  /// <summary>An integer column of any width, or <paramref name="otherwise"/>.</summary>
  /// <param name="column">The column's name.</param>
  /// <param name="otherwise">The value when the row has no such column or it is NULL.</param>
  /// <returns>The value.</returns>
  public long? GetInt64(string column, long? otherwise = null) =>
    _value(column, out var i) ? Convert.ToInt64(_reader.GetValue(i), CultureInfo.InvariantCulture) : otherwise;

  /// <summary>A boolean column, or <paramref name="otherwise"/>.</summary>
  /// <param name="column">The column's name.</param>
  /// <param name="otherwise">The value when the row has no such column or it is NULL.</param>
  /// <returns>The value.</returns>
  public bool GetBoolean(string column, bool otherwise = false) => _value(column, out var i) ? _reader.GetBoolean(i) : otherwise;

  /// <summary>An instant column (the provider's own, or text), or <paramref name="otherwise"/>.</summary>
  /// <param name="column">The column's name.</param>
  /// <param name="otherwise">The value when the row has no such column or it is NULL.</param>
  /// <returns>The value.</returns>
  public DateTimeOffset GetDateTimeOffset(string column, DateTimeOffset otherwise = default) =>
    _value(column, out var i) ? _reader.GetFieldValue<DateTimeOffset>(i) : otherwise;
}
