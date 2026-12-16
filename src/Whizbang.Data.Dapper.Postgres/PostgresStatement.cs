// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Data.Common;
using System.Globalization;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres;

// upstream-workaround: DapperLib/DapperAOT#251
/// <summary>
/// One statement run without Dapper, for a call that must be cancellable while its SQL is chosen at run time (#3136).
/// </summary>
/// <remarks>
/// <para>
/// Dapper.AOT generates every other call in the driver, and takes a call's cancellation from a
/// <see cref="CancellationToken"/> member of its arguments. When the SQL is not a constant, the code it generates to read
/// that member does not compile (Dapper.AOT 1.1.0), so a call that carries both runs here instead: the stores'
/// statements, whose SQL each store supplies, and which the base stores have always run cancellably.
/// </para>
/// <para>
/// It binds what Dapper bound: a value is added only when the statement names it (<c>@Name</c>, compared ignoring
/// case), with the <see cref="DbType"/> Dapper gave its type, so a null still has a type. A row is read the way Dapper
/// read it: by column name, ignoring case, a missing column or a NULL leaving the member as it was. The command is the
/// framework's (<see cref="WhizbangCommand.CreateWhizbangCommand(DbConnection)"/>), attributed and healed (#3019).
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresStatementTests.cs</tests>
internal sealed class PostgresStatement : IAsyncDisposable {
  private readonly DbCommand _command;

  private PostgresStatement(DbCommand command) => _command = command;

  /// <summary>A statement on <paramref name="connection"/>, in <paramref name="transaction"/> when one is given.</summary>
  /// <param name="connection">An open connection the driver opened (a <see cref="DbConnection"/>).</param>
  /// <param name="sql">The statement.</param>
  /// <param name="transaction">The transaction it runs in, if any.</param>
  /// <returns>The statement, with nothing bound.</returns>
  internal static PostgresStatement On(IDbConnection connection, string sql, IDbTransaction? transaction = null) {
    var command = ((DbConnection)connection).CreateWhizbangCommand();
    command.CommandText = sql;
    command.Transaction = (DbTransaction?)transaction;
    return new PostgresStatement(command);
  }

  /// <summary>Binds a uuid.</summary>
  internal PostgresStatement Bind(string name, Guid value) => _bind(name, DbType.Guid, value);

  /// <summary>Binds a uuid, or a NULL typed as one.</summary>
  internal PostgresStatement Bind(string name, Guid? value) => _bind(name, DbType.Guid, value);

  /// <summary>Binds a bigint.</summary>
  internal PostgresStatement Bind(string name, long value) => _bind(name, DbType.Int64, value);

  /// <summary>Binds an integer.</summary>
  internal PostgresStatement Bind(string name, int value) => _bind(name, DbType.Int32, value);

  /// <summary>Binds text, or a NULL typed as text.</summary>
  internal PostgresStatement Bind(string name, string? value) => _bind(name, DbType.String, value);

  /// <summary>Binds a timestamptz.</summary>
  internal PostgresStatement Bind(string name, DateTimeOffset value) => _bind(name, DbType.DateTimeOffset, value);

  /// <summary>Runs the statement.</summary>
  /// <returns>The rows it affected.</returns>
  internal Task<int> ExecuteAsync(CancellationToken cancellationToken) => _command.ExecuteNonQueryAsync(cancellationToken);

  /// <summary>Runs the statement and reads its first column of its first row.</summary>
  /// <returns>The value, or null when there is no row or the value is NULL.</returns>
  internal async Task<object?> ScalarAsync(CancellationToken cancellationToken) =>
    await _command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is { } value and not DBNull ? value : null;

  /// <summary>Runs the statement and reads its first column of its first row as a bigint.</summary>
  /// <returns>The value, or null when there is no row or the value is NULL.</returns>
  internal async Task<long?> ScalarInt64Async(CancellationToken cancellationToken) =>
    await ScalarAsync(cancellationToken).ConfigureAwait(false) is { } value ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : null;

  /// <summary>Runs the statement and reads every row with <paramref name="read"/>, in order.</summary>
  /// <param name="read">Reads one row, given the reader and its columns.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows.</returns>
  internal async Task<List<T>> QueryAsync<T>(Func<Row, T> read, CancellationToken cancellationToken) {
    await using var reader = await _command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var row = new Row(reader);
    var rows = new List<T>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      rows.Add(read(row));
    }
    return rows;
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() => _command.DisposeAsync();

  private PostgresStatement _bind(string name, DbType type, object? value) {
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

  /// <summary>The current row of a reader, read by column name ignoring case.</summary>
  internal sealed class Row {
    private readonly DbDataReader _reader;
    private readonly Dictionary<string, int> _ordinals = new(StringComparer.OrdinalIgnoreCase);

    internal Row(DbDataReader reader) {
      _reader = reader;
      for (var i = 0; i < reader.FieldCount; i++) {
        _ordinals.TryAdd(reader.GetName(i), i);
      }
    }

    /// <summary>The column's value, or false when the row has no such column or its value is NULL.</summary>
    private bool _value(string column, out int ordinal) =>
      _ordinals.TryGetValue(column, out ordinal) && !_reader.IsDBNull(ordinal);

    /// <summary>The first column, as text, or null when it is NULL.</summary>
    internal string? First() => _reader.IsDBNull(0) ? null : _reader.GetString(0);

    /// <summary>A uuid column, or <paramref name="otherwise"/>.</summary>
    internal Guid? Guid(string column, Guid? otherwise = null) => _value(column, out var i) ? _reader.GetGuid(i) : otherwise;

    /// <summary>A text column, or <paramref name="otherwise"/>.</summary>
    internal string? String(string column, string? otherwise = null) => _value(column, out var i) ? _reader.GetString(i) : otherwise;

    /// <summary>An integer column of any width, or <paramref name="otherwise"/>.</summary>
    internal long? Int64(string column, long? otherwise = null) =>
      _value(column, out var i) ? Convert.ToInt64(_reader.GetValue(i), CultureInfo.InvariantCulture) : otherwise;

    /// <summary>A boolean column, or <paramref name="otherwise"/>.</summary>
    internal bool Boolean(string column, bool otherwise = false) => _value(column, out var i) ? _reader.GetBoolean(i) : otherwise;

    /// <summary>A timestamptz column, or <paramref name="otherwise"/>.</summary>
    internal DateTimeOffset DateTimeOffset(string column, DateTimeOffset otherwise = default) =>
      _value(column, out var i) ? _reader.GetFieldValue<DateTimeOffset>(i) : otherwise;
  }
}
