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
/// connections on the address a test connects to.
/// </summary>
/// <remarks>
/// The ready line counts only after a "listening on IPv4/IPv6 address" line in the same stream. One server process writes
/// both lines to one stream in that order, so the rule needs no order between the two streams, which
/// <c>docker logs</c> hands to separate pipes and nothing keeps (#3301). The image's temporary init server listens only
/// on its Unix socket, so its ready line never counts, whichever stream it goes to; a restarted server runs no init and
/// its own lines are all there is.
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/PostgresLogReadinessTests.cs</tests>
internal sealed class PostgresLogReadiness {
  private const string READY = "database system is ready to accept connections";
  private const string LISTENING_ON_IPV4 = "listening on IPv4 address";
  private const string LISTENING_ON_IPV6 = "listening on IPv6 address";
  private readonly object _lock = new();
  private bool _outputListensOnTcp;
  private bool _errorListensOnTcp;

  /// <summary>Reads one line of the log and returns whether the server is now ready.</summary>
  /// <param name="stream">The stream the line came from.</param>
  /// <param name="line">The line.</param>
  /// <returns>True once the line shows the server accepting connections on a TCP address.</returns>
  internal bool Observe(LogStream stream, string line) {
    lock (_lock) {
      if (line.Contains(LISTENING_ON_IPV4, StringComparison.Ordinal)
          || line.Contains(LISTENING_ON_IPV6, StringComparison.Ordinal)) {
        if (stream == LogStream.StandardOutput) {
          _outputListensOnTcp = true;
        } else {
          _errorListensOnTcp = true;
        }
        return false;
      }
      var listensOnTcp = stream == LogStream.StandardOutput ? _outputListensOnTcp : _errorListensOnTcp;
      return listensOnTcp && line.Contains(READY, StringComparison.Ordinal);
    }
  }
}
