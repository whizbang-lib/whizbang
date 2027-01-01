// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The command every framework statement on PostgreSQL runs as. Each statement is attributed to the mechanism that ran it
/// (<see cref="WhizbangCommand"/>), and a statement that meets a pooled session another client left read-only is healed
/// (<see cref="ReadOnlySessionHeal"/>), whichever way it is executed: as a reader, a scalar or a non-query, synchronously
/// or not, and whatever type the caller holds it as.
/// </summary>
/// <remarks>
/// <para>
/// Created by the factory (<see cref="WhizbangCommand.CreateWhizbangCommand(NpgsqlConnection)"/>, and its overloads for a
/// connection held as <see cref="DbConnection"/> and for a data source), or constructed directly in place of an
/// <see cref="NpgsqlCommand"/>. The Postgres drivers construct no other command: their banned-symbol list refuses
/// Npgsql's own constructor, a connection's or a data source's <c>CreateCommand</c>, a batch, and Npgsql's reader
/// methods, and Entity Framework Core contexts configured with <c>UseWhizbangFunctions()</c> create their commands as
/// this type too.
/// </para>
/// <para>
/// Npgsql's <c>ExecuteReader</c> and <c>ExecuteReaderAsync</c> hide <see cref="DbCommand"/>'s with methods of their own that
/// are not virtual, so a reader read through a variable typed <see cref="NpgsqlCommand"/> would skip anything a
/// subclass does. This type hides them in turn, so a reader read through it, or through <see cref="DbCommand"/>, reaches
/// the heal.
/// </para>
/// <para>
/// A statement that succeeds is sent once, as itself: the heal costs nothing until a statement fails with SQLSTATE 25006
/// on a connection whose session other borrowers share.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadOnlySession/RawCommandGuardTests.cs</tests>
public sealed class WhizbangNpgsqlCommand : NpgsqlCommand {
  private readonly bool _attributed;
  private readonly NpgsqlDataSource? _dataSource;
  private DbMechanism _mechanism = DbMechanism.Untagged;
  private long _startedAt;
  private bool _pending;

  /// <summary>Creates an attributed command, in place of <see cref="NpgsqlCommand"/>'s constructor.</summary>
  /// <param name="commandText">The statement text, attributed to the mechanism open as it is set.</param>
  /// <param name="connection">The connection the command runs on.</param>
  /// <param name="transaction">The transaction it runs in, if any.</param>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs:TheOperationLedger_AConstructedCommand_WritesOnAPoisonedSessionAsync</tests>
  public WhizbangNpgsqlCommand(string? commandText, NpgsqlConnection? connection, NpgsqlTransaction? transaction = null)
    : this(connection, attributed: true, dataSource: null) {
    Transaction = transaction;
    CommandText = commandText;
  }

  /// <summary>Creates a command on <paramref name="connection"/>, or one that opens its own from <paramref name="dataSource"/>.</summary>
  /// <param name="connection">The connection the command runs on.</param>
  /// <param name="attributed">Whether the command attributes and records its statements itself.</param>
  /// <param name="dataSource">The data source the command opens a connection from as it first runs, and closes with it.</param>
#pragma warning disable RS0030 // the framework's command is an Npgsql command
  internal WhizbangNpgsqlCommand(NpgsqlConnection? connection, bool attributed, NpgsqlDataSource? dataSource) : base(null, connection) {
#pragma warning restore RS0030
    _attributed = attributed;
    _dataSource = dataSource;
    if (SchemaCommandTimeout.Ambient is { } schemaTimeoutSeconds) {
      CommandTimeout = schemaTimeoutSeconds;
    }
  }

  /// <summary>
  /// The connection the command runs on. An <see cref="AttributedDbConnection"/> given here is its own connection, which
  /// is what the command runs on: Dapper.AOT assigns the connection a call was made on to the command it created from it
  /// (#3136), and Npgsql's command takes only an <see cref="NpgsqlConnection"/>.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperCommandAttributionTests.cs</tests>
  protected override DbConnection? DbConnection {
    get => base.DbConnection;
    set => base.DbConnection = value is AttributedDbConnection attributed ? attributed.Inner : value;
  }

  /// <summary>
  /// A command that heals but never attributes: for the liveness connection, whose statements must reach the database
  /// exactly as written (its <c>application_name</c> is what joins an instance to its session), and for Entity Framework
  /// Core's commands, which its own interceptor attributes.
  /// </summary>
  /// <param name="connection">The connection the command runs on.</param>
  /// <param name="commandText">The statement text, sent as written.</param>
  /// <returns>The command.</returns>
  internal static WhizbangNpgsqlCommand Unattributed(NpgsqlConnection connection, string? commandText = null) =>
    new(connection, attributed: false, dataSource: null) { CommandText = commandText };

  /// <inheritdoc />
  /// <remarks>
  /// The text is annotated as it is set (the setter is virtual, so every caller reaches it whatever type it holds the
  /// command as), and the statement is recorded when the command is disposed, which is the one point every execution
  /// path passes: the rows are the driver's per-statement row counts by then, and the duration runs from the text being
  /// set.
  /// </remarks>
  [AllowNull]
  public override string CommandText {
    get => base.CommandText;
    set {
      if (!_attributed) {
        base.CommandText = value;
        return;
      }
      // A command given new text after it ran is a second statement: the first is recorded first.
      _recordIfExecuted();
      var mechanism = DbMechanismScope.Current;
      _mechanism = mechanism ?? DbMechanism.Untagged;
      base.CommandText = mechanism is null || value is null ? value : WhizbangCommand.Annotate(value, mechanism);
      _startedAt = TimeProvider.System.GetTimestamp();
      _pending = true;
    }
  }

  /// <summary>Runs the command as a reader, through the heal.</summary>
  /// <param name="behavior">How the reader behaves.</param>
  /// <returns>The reader.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs:SynchronousStatements_AreHealedAsync</tests>
  public new NpgsqlDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default) =>
    (NpgsqlDataReader)ExecuteDbDataReader(behavior);

  /// <summary>Runs the command as a reader, through the heal.</summary>
  /// <param name="cancellationToken">Cancels the statement.</param>
  /// <returns>The reader.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs:AFactoryCommand_ReadThroughItsOwnType_IsHealedAsync</tests>
  public new Task<NpgsqlDataReader> ExecuteReaderAsync(CancellationToken cancellationToken = default) =>
    ExecuteReaderAsync(CommandBehavior.Default, cancellationToken);

  /// <summary>Runs the command as a reader, through the heal.</summary>
  /// <param name="behavior">How the reader behaves.</param>
  /// <param name="cancellationToken">Cancels the statement.</param>
  /// <returns>The reader.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs:AFactoryCommand_ReadThroughItsOwnType_IsHealedAsync</tests>
  public new async Task<NpgsqlDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken = default) =>
    (NpgsqlDataReader)await ExecuteDbDataReaderAsync(behavior, cancellationToken).ConfigureAwait(false);

  /// <inheritdoc />
  public override int ExecuteNonQuery() {
    _open();
    try {
      return _answered(base.ExecuteNonQuery());
    } catch (PostgresException failure) when (ReadOnlySessionHeal.Applies(failure, Connection!)) {
      return ReadOnlySessionHeal.Retry(this, failure, static retry => retry.ExecuteNonQuery());
    }
  }

  /// <inheritdoc />
  public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) {
    await _openAsync(cancellationToken).ConfigureAwait(false);
    try {
      return _answered(await base.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false));
    } catch (PostgresException failure) when (ReadOnlySessionHeal.Applies(failure, Connection!)) {
      return await ReadOnlySessionHeal.RetryAsync(this, failure, static (retry, ct) => retry.ExecuteNonQueryAsync(ct), cancellationToken)
        .ConfigureAwait(false);
    }
  }

  /// <inheritdoc />
  public override object? ExecuteScalar() {
    _open();
    try {
      return _answered(base.ExecuteScalar());
    } catch (PostgresException failure) when (ReadOnlySessionHeal.Applies(failure, Connection!)) {
      return ReadOnlySessionHeal.Retry(this, failure, static retry => retry.ExecuteScalar());
    }
  }

  /// <inheritdoc />
  public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) {
    await _openAsync(cancellationToken).ConfigureAwait(false);
    try {
      return _answered(await base.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    } catch (PostgresException failure) when (ReadOnlySessionHeal.Applies(failure, Connection!)) {
      return await ReadOnlySessionHeal.RetryAsync(this, failure, static (retry, ct) => retry.ExecuteScalarAsync(ct), cancellationToken)
        .ConfigureAwait(false);
    }
  }

  /// <inheritdoc />
  protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) {
    _open();
    try {
      return _answered(base.ExecuteDbDataReader(behavior));
    } catch (PostgresException failure) when (ReadOnlySessionHeal.Applies(failure, Connection!)) {
      return ReadOnlySessionHeal.Retry(this, failure, retry => retry.ExecuteReader(behavior));
    }
  }

  /// <inheritdoc />
  protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) {
    await _openAsync(cancellationToken).ConfigureAwait(false);
    try {
      return _answered(await base.ExecuteDbDataReaderAsync(behavior, cancellationToken).ConfigureAwait(false));
    } catch (PostgresException failure) when (ReadOnlySessionHeal.Applies(failure, Connection!)) {
      return await ReadOnlySessionHeal.RetryAsync(this, failure, (retry, ct) => retry.ExecuteReaderAsync(behavior, ct), cancellationToken)
        .ConfigureAwait(false);
    }
  }

  /// <inheritdoc />
  protected override void Dispose(bool disposing) {
    _recordIfExecuted();
    if (_dataSource is not null) {
      Connection?.Dispose();
    }
    base.Dispose(disposing);
  }

  // The server answered: what tells a busy server from a lost one when the datastore's probe goes unanswered (#2988).
  private TResult _answered<TResult>(TResult result) {
    OperatingMode.PostgresAnswers.Count(Connection!);
    return result;
  }

  // A command made from a data source opens its connection as it first runs, as Npgsql's data source command does.
  private void _open() {
    if (_dataSource is not null && Connection is null) {
      Connection = _dataSource.OpenConnection();
    }
  }

  private async ValueTask _openAsync(CancellationToken cancellationToken) {
    if (_dataSource is not null && Connection is null) {
      Connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  private void _recordIfExecuted() {
    // The driver fills Statements when it executes the text; a command never executed has none and records nothing.
    // Pending makes each text count once, however often the command is disposed. A command whose statements another
    // recorder counts (Entity Framework Core's) is never pending.
#pragma warning disable CS0618 // Statements carries the per-statement row counts this records; the batch API is not what the caller used
    var statements = Statements;
#pragma warning restore CS0618
    if (!_pending || statements.Count == 0) {
      return;
    }
    _pending = false;
    long rows = 0;
    foreach (var statement in statements) {
      rows += (long)statement.Rows;
    }
    DbStatementMetrics.Record(_mechanism, TimeProvider.System.GetElapsedTime(_startedAt), rows);
  }
}
