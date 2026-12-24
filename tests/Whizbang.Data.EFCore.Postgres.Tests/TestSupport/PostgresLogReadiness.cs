// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

/// <summary>The output stream of a container a log line came from.</summary>
internal enum LogStream {
  /// <summary>The container's standard output.</summary>
  StandardOutput,

  /// <summary>The container's standard error.</summary>
  StandardError,
}

/// <summary>
/// Reads a PostgreSQL container's log, as <c>docker logs --follow</c> streams it, and says when the server accepts
/// connections.
/// </summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/PostgresLogReadinessTests.cs</tests>
internal sealed class PostgresLogReadiness {
  private const string READY = "database system is ready to accept connections";
  private const string INIT_COMPLETE = "PostgreSQL init process complete";
  private readonly object _lock = new();
  private bool _seenInitComplete;

  /// <summary>Reads one line of the log and returns whether the server is now ready.</summary>
  /// <param name="stream">The stream the line came from.</param>
  /// <param name="line">The line.</param>
  /// <returns>True once the line shows the server accepting connections.</returns>
  internal bool Observe(LogStream stream, string line) {
    lock (_lock) {
      if (!_seenInitComplete && line.Contains(INIT_COMPLETE, StringComparison.Ordinal)) {
        _seenInitComplete = true;
        return false;
      }
      return _seenInitComplete && line.Contains(READY, StringComparison.Ordinal);
    }
  }
}
