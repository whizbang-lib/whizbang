// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>
/// Whether the service's PostgreSQL database answers (#2988): runs <c>SELECT 1</c> on one connection of its own, kept open
/// and used again by every probe. It is opened as the service's own work opens one (the same host, role and credentials)
/// and outside its pool, so a pool whose every connection is at work says nothing about the database, and never looks
/// like a lost one. It reads no table, so a migration cannot hold it up.
/// </summary>
/// <remarks>
/// <para>
/// The cost is one connection per instance: a backend on a direct connection, and only a client connection on a
/// transaction-mode pooler, which lends it a backend for the moment of the statement. A probe opens a connection only
/// when it has none, so a server short of connection slots is asked for one more once, not on every probe.
/// </para>
/// <para>
/// A kept session that fails (the server ended it, a pooler dropped it) says nothing about the server on its own: the
/// probe asks again on a new one, and that answer counts.
/// </para>
/// <para>
/// Disposing neither waits for a running probe nor closes the connection under it. Npgsql allows neither: closed under a
/// statement, a connection can wait for ever, and under a login it throws. Whoever holds the gate last closes the session.
/// </para>
/// </remarks>
/// <docs>operations/operating-mode/disconnected#probing</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresDatastoreProbeTests.cs</tests>
internal sealed partial class PostgresDatastoreProbe : IDatastoreProbe, IAsyncDisposable, IDisposable {
  private readonly Func<NpgsqlConnection> _template;
  private readonly string? _applicationName;
  private readonly ILogger _logger;
  // The monitor and a health check may ask at the same moment, and a connection runs one statement at a time. Not
  // disposed: a probe may still hold it when the container is disposed.
  private readonly SemaphoreSlim _gate = new(1, 1);
  private NpgsqlConnection? _kept;
  private volatile bool _disposed;
  private volatile PostgresAnswers? _answers;

  /// <summary>Creates the probe.</summary>
  /// <param name="template">A connection, not opened, of the kind the service's own work uses: its settings and credentials are taken.</param>
  /// <param name="applicationName">What the kept session is called on the server; null keeps the template's name.</param>
  /// <param name="logger">The logger.</param>
  internal PostgresDatastoreProbe(Func<NpgsqlConnection> template, string? applicationName, ILogger logger) {
    _template = template;
    _applicationName = applicationName;
    _logger = logger;
  }

  /// <inheritdoc />
  /// <remarks>Counted per server and port by every statement the framework runs there, this probe's included.</remarks>
  public long AnswersSeen => _answers?.Seen ?? 0;

  /// <summary>Whether a session is kept for the next probe.</summary>
  internal bool HoldsASession => _kept is not null;

  /// <inheritdoc />
  public async Task ProbeAsync(CancellationToken cancellationToken) {
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      ObjectDisposedException.ThrowIf(_disposed, this);
      if (_kept is { State: ConnectionState.Open } kept) {
        try {
          await _askAsync(kept, cancellationToken).ConfigureAwait(false);
          return;
        } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
          LogSessionLost(_logger, ex);
        }
      }
      await _askAsync(await _openAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    } finally {
      _ = _gate.Release();
      if (_disposed) {
        // Disposed meanwhile, which left the session to this probe.
        await DisposeAsync().ConfigureAwait(false);
      }
    }
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    _disposed = true;
    if (await _gate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false)) {
      try {
        await _dropAsync().ConfigureAwait(false);
      } finally {
        _ = _gate.Release();
      }
    }
  }

  /// <inheritdoc />
  public void Dispose() {
    _disposed = true;
    if (_gate.Wait(0, CancellationToken.None)) {
      try {
        _kept?.Dispose();
        _kept = null;
      } finally {
        _ = _gate.Release();
      }
    }
  }

  /// <summary>Closes the kept session. The caller holds the gate, so nothing uses it.</summary>
  private async ValueTask _dropAsync() {
    if (_kept is { } kept) {
      _kept = null;
      await kept.DisposeAsync().ConfigureAwait(false);
    }
  }

  /// <summary>Opens the session every later probe uses, in place of the last one. One that did not open is replaced by the next probe.</summary>
  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    await _dropAsync().ConfigureAwait(false);
    await using var template = _template();
    var settings = new NpgsqlConnectionStringBuilder(template.ConnectionString) { Pooling = false };
    if (_applicationName is not null) {
      settings.ApplicationName = _applicationName;
    }
    // The clone carries the credentials, which the template's string no longer does; a rotating password is read anew.
    var connection = await template.CloneWithAsync(settings.ConnectionString, cancellationToken).ConfigureAwait(false);
    _kept = connection;
    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    _answers = PostgresAnswers.Of(connection);
    return connection;
  }

  private static async Task _askAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var command = connection.CreateWhizbangCommand();
    command.CommandText = "SELECT 1";
    _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
    Message = "The datastore probe's kept session ended; asking again on a new one")]
  static partial void LogSessionLost(ILogger logger, Exception exception);
}
