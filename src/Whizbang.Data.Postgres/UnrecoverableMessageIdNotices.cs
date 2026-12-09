// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// #2949: the notice <c>wh_recover_dead_letter</c> raises (migration 1038) when it settles an outbox dead letter whose
/// message id is not a UUIDv7 instead of re-entering it, and the one log line it becomes. Dispatch refuses such an id, so
/// re-entering it only dead-lettered it again; the only such messages are schedule occurrences claimed before #2599.
/// </summary>
/// <docs>operations/dead-letter-queue/recovery</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/UnrecoverableMessageIdNoticesTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PreTimeOrderedOccurrenceRecoveryTests.cs:TheRecoveryService_LogsOneLine_NamingTheDeadLetterAndTheIdAsync</tests>
internal static partial class UnrecoverableMessageIdNotices {
  /// <summary>The notice's prefix; the dead letter's id and the message's id follow, separated by a space.</summary>
  internal const string PREFIX = "whizbang.dead_letter_unrecoverable_id ";

  private const int GUID_LENGTH = 36;

  /// <summary>Reads the dead letter and the message id from the notice; false for any other notice.</summary>
  /// <param name="messageText">The notice's text.</param>
  /// <param name="deadLetterId">The settled dead letter.</param>
  /// <param name="messageId">The message id dispatch refuses.</param>
  /// <returns>True for this notice, well formed.</returns>
  internal static bool TryRead(string? messageText, out Guid deadLetterId, out Guid messageId) {
    deadLetterId = Guid.Empty;
    messageId = Guid.Empty;
    if (messageText?.StartsWith(PREFIX, StringComparison.Ordinal) != true
        || messageText.Length != PREFIX.Length + GUID_LENGTH + 1 + GUID_LENGTH) {
      return false;
    }
    var rest = messageText.AsSpan(PREFIX.Length);
    if (!Guid.TryParse(rest[..GUID_LENGTH], out var deadLetter) || !Guid.TryParse(rest[(GUID_LENGTH + 1)..], out var message)) {
      return false;
    }
    deadLetterId = deadLetter;
    messageId = message;
    return true;
  }

  /// <summary>Logs each such notice <paramref name="connection"/> receives until the scope is disposed.</summary>
  /// <param name="connection">The connection the recovery runs on.</param>
  /// <param name="logger">Where the line is written; null writes nothing.</param>
  /// <returns>The scope; disposing it stops watching.</returns>
  internal static Scope Watch(NpgsqlConnection connection, ILogger? logger) => new(connection, logger);

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Dead letter {DeadLetterId} is settled PermanentlyFailed, not recovered: its message id {MessageId} is not a "
      + "UUIDv7, which dispatch refuses, so every recovery would only dead-letter it again (a schedule occurrence claimed "
      + "before #2599; the schedule's next fire carries its own id)")]
  private static partial void LogSettled(ILogger logger, Guid deadLetterId, Guid messageId);

  /// <summary>Writes the line for one notice's text, when it is this notice and there is a logger.</summary>
  internal static void Observe(string? messageText, ILogger? logger) {
    if (logger is not null && TryRead(messageText, out var deadLetterId, out var messageId)) {
      LogSettled(logger, deadLetterId, messageId);
    }
  }

  /// <summary>A watch over one connection's notices.</summary>
  internal sealed class Scope : IDisposable {
    private readonly NpgsqlConnection _connection;
    private readonly ILogger? _logger;

    internal Scope(NpgsqlConnection connection, ILogger? logger) {
      ArgumentNullException.ThrowIfNull(connection);
      _connection = connection;
      _logger = logger;
      _connection.Notice += _onNotice;
    }

    /// <inheritdoc />
    public void Dispose() => _connection.Notice -= _onNotice;

    private void _onNotice(object? sender, NpgsqlNoticeEventArgs e) => Observe(e.Notice.MessageText, _logger);
  }
}
