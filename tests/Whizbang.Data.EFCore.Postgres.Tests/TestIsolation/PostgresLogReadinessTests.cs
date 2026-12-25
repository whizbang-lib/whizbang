// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// #3301: a dedicated server is ready when its log says so, whatever order the two streams of that log are read in.
/// </summary>
/// <remarks>
/// The image's first start initializes the data directory on a temporary, socket-only server whose log, and the
/// entrypoint's "init process complete", go to standard output, and then starts the real server, whose log goes to
/// standard error. <c>docker logs --follow</c> hands the two streams to two pipes, read by two threads, so nothing orders
/// a line of one against a line of the other. When the follower starts after the server is up (as it does on a loaded
/// host, where every docker command is slow), both backlogs arrive at once and either can be read first. The lines here
/// are the image's own (pgvector/pgvector:pg17), split by stream as <c>docker logs</c> reports them.
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/PostgresLogReadiness.cs</code-under-test>
[Category("Shard5")]
public class PostgresLogReadinessTests {
  private static readonly string[] _temporaryServer = [
    "2026-12-24 20:42:32.403 UTC [47] LOG:  listening on Unix socket \"/var/run/postgresql/.s.PGSQL.5432\"",
    "2026-12-24 20:42:32.408 UTC [47] LOG:  database system is ready to accept connections",
    "waiting for server to shut down....2026-12-24 20:42:32.540 UTC [47] LOG:  database system is shut down",
    "PostgreSQL init process complete; ready for start up.",
  ];

  private static readonly string[] _server = [
    "2026-12-24 20:42:32.660 UTC [1] LOG:  listening on IPv4 address \"0.0.0.0\", port 5432",
    "2026-12-24 20:42:32.660 UTC [1] LOG:  listening on IPv6 address \"::\", port 5432",
    "2026-12-24 20:42:32.662 UTC [1] LOG:  listening on Unix socket \"/var/run/postgresql/.s.PGSQL.5432\"",
    "2026-12-24 20:42:32.668 UTC [1] LOG:  database system is ready to accept connections",
  ];

  private static bool _readAll(PostgresLogReadiness readiness, LogStream stream, IEnumerable<string> lines) =>
    lines.Aggregate(false, (ready, line) => readiness.Observe(stream, line) || ready);

  [Test]
  public async Task TheServer_IsReady_WhenItsStandardOutputIsReadBeforeItsStandardErrorAsync() {
    var readiness = new PostgresLogReadiness();

    var readyOnOutput = _readAll(readiness, LogStream.StandardOutput, _temporaryServer);
    var readyOnError = _readAll(readiness, LogStream.StandardError, _server);

    await Assert.That(readyOnOutput).IsFalse().Because("the temporary server listens on no address a test can reach");
    await Assert.That(readyOnError).IsTrue();
  }

  [Test]
  public async Task TheServer_IsReady_WhenItsStandardErrorIsReadBeforeItsStandardOutputAsync() {
    var readiness = new PostgresLogReadiness();

    var readyOnError = _readAll(readiness, LogStream.StandardError, _server);
    var readyOnOutput = _readAll(readiness, LogStream.StandardOutput, _temporaryServer);

    await Assert.That(readyOnError || readyOnOutput).IsTrue()
      .Because("the real server's ready line was read; that the other pipe's lines came later says nothing about the server");
  }

  [Test]
  public async Task TheTemporaryServer_IsNotReady_InEitherStreamAsync() {
    var onOutput = new PostgresLogReadiness();
    var onError = new PostgresLogReadiness();

    await Assert.That(_readAll(onOutput, LogStream.StandardOutput, _temporaryServer)).IsFalse();
    await Assert.That(_readAll(onError, LogStream.StandardError, _temporaryServer)).IsFalse()
      .Because("a server listening only on its socket is the image's init server, wherever its log goes");
  }

  [Test]
  public async Task ARestartedServer_IsReady_OnItsOwnLogAsync() {
    var readiness = new PostgresLogReadiness();

    await Assert.That(_readAll(readiness, LogStream.StandardError, _server)).IsTrue()
      .Because("a restart runs no init, so the log from the restart on holds only the real server");
  }

  [Test]
  public async Task TheServer_IsReady_WhenItsOwnLogGoesToStandardOutputAsync() {
    var readiness = new PostgresLogReadiness();

    await Assert.That(_readAll(readiness, LogStream.StandardOutput, _server)).IsTrue()
      .Because("which stream the image sends the real server's log to is the image's choice, not the rule's");
  }

  [Test]
  public async Task AReadyLine_DoesNotCount_ForAServerListeningOnTcpInTheOtherStreamAsync() {
    var readiness = new PostgresLogReadiness();

    var listening = readiness.Observe(LogStream.StandardError, _server[0]);
    var temporaryReady = readiness.Observe(LogStream.StandardOutput, _temporaryServer[1]);

    await Assert.That(listening || temporaryReady).IsFalse()
      .Because("a ready line belongs to the server whose own stream it is in");
  }
}
