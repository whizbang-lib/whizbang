// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// What both Postgres work coordinators send and read for the inbox drain's storing fetch (migration 1142, #2958): the
/// fetch that stores the held, not yet stored received events of the streams it names before it returns them, and the
/// notice its store pass raises when it steps aside for a concurrent claim, which is logged with the streams it names.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DrainStoreCoordinatorTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperDrainStoreTests.cs</tests>
internal static partial class InboxDrainStoreSql {
  /// <summary>The drain's storing fetch.</summary>
  public const string FETCH_FUNCTION = "fetch_inbox_batch_stored";

  /// <summary>The notice the store pass raises when it steps aside; the streams follow the equals sign.</summary>
  public const string STEPPED_ASIDE_NOTICE = "whizbang.inbox_store_stepped_aside=";

  /// <summary>
  /// Logs every step-aside notice <paramref name="connection"/> receives while the returned watch lives. Wrap the storing
  /// fetch in it.
  /// </summary>
  /// <param name="connection">The connection the fetch runs on.</param>
  /// <param name="logger">Where a step-aside is logged; null logs nothing.</param>
  /// <returns>The watch; dispose it once the fetch has run.</returns>
  public static IDisposable Watch(NpgsqlConnection connection, ILogger? logger) => new StepAsideWatch(connection, logger);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "The inbox drain's store pass stepped aside for streams {Streams}: a concurrent claim of this instance is storing them; their events are stored by it or by the next fetch.")]
  static partial void LogSteppedAside(ILogger logger, string streams);

  private sealed class StepAsideWatch : IDisposable {
    private readonly NpgsqlConnection _connection;
    private readonly ILogger? _logger;

    public StepAsideWatch(NpgsqlConnection connection, ILogger? logger) {
      _connection = connection;
      _logger = logger;
      _connection.Notice += _onNotice;
    }

    public void Dispose() => _connection.Notice -= _onNotice;

    private void _onNotice(object? sender, NpgsqlNoticeEventArgs e) {
      if (_logger is not null && e.Notice.MessageText.StartsWith(STEPPED_ASIDE_NOTICE, StringComparison.Ordinal)) {
        LogSteppedAside(_logger, e.Notice.MessageText[STEPPED_ASIDE_NOTICE.Length..]);
      }
    }
  }
}
