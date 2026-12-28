// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Counts the dead rows a <c>VACUUM (FULL, VERBOSE)</c> could not remove yet, from what the server itself reports (#3368).
/// </summary>
/// <remarks>
/// <para>
/// The rewrite's copy counts the dead rows it had to keep because a transaction still open might see them, and
/// <c>VERBOSE</c> sends that count to the client: "found N removable, M nonremovable row versions in P pages", detail "D
/// dead row versions cannot be removed yet". It needs no right beyond the rewrite's own, and it is the rewrite's own
/// count, so it misses no row and counts none that died after the rewrite, as a later statistics read would.
/// </para>
/// <para>
/// The text is translated by the server's <c>lc_messages</c>, so the message is recognized by the routine that raised it,
/// which is not, and the count is the first number of its detail. A server that sends no such message counts as 0.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/storage-maintenance#rewrite-held-by-an-older-transaction</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/UnremovableDeadRowNoticesTests.cs</tests>
internal static class UnremovableDeadRowNotices {
  /// <summary>The PostgreSQL routine that copies the table and reports the count.</summary>
  private const string COPY_ROUTINE = "copy_table_data";

  /// <summary>Starts counting what <paramref name="connection"/> receives. Wrap the rewrite in it and dispose it after.</summary>
  /// <param name="connection">The connection the rewrite runs on.</param>
  /// <returns>The watch, whose count is complete once the rewrite returned.</returns>
  internal static Watch Start(NpgsqlConnection connection) => new(connection);

  /// <summary>The count a server message carries, or 0 when it carries none.</summary>
  /// <param name="routine">The server routine that raised the message.</param>
  /// <param name="detail">The message's detail.</param>
  /// <returns>The dead rows the copy could not remove yet.</returns>
  internal static long Read(string? routine, string? detail) {
    if (routine != COPY_ROUTINE) {
      return 0;
    }
    var rest = detail.AsSpan();
    var start = rest.IndexOfAnyInRange('0', '9');
    if (start < 0) {
      return 0;
    }
    rest = rest[start..];
    var end = rest.IndexOfAnyExceptInRange('0', '9');
    return long.Parse(end < 0 ? rest : rest[..end], NumberStyles.None, CultureInfo.InvariantCulture);
  }

  /// <summary>One rewrite's count.</summary>
  internal sealed class Watch : IDisposable {
    private readonly NpgsqlConnection _connection;

    internal Watch(NpgsqlConnection connection) {
      _connection = connection;
      _connection.Notice += _onNotice;
    }

    /// <summary>The dead rows the rewrite reported it could not remove yet.</summary>
    internal long DeadRows { get; private set; }

    /// <inheritdoc />
    public void Dispose() => _connection.Notice -= _onNotice;

    private void _onNotice(object? sender, NpgsqlNoticeEventArgs e) => DeadRows += Read(e.Notice.Routine, e.Notice.Detail);
  }
}
