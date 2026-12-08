// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Pooler;

/// <summary>
/// A private pgbouncer in front of the shared test server, pooling in transaction mode as production does: each
/// transaction may reach a different server connection. Shared by every test that runs framework code through a
/// transaction-mode pooler (#2518, #2910).
/// </summary>
internal static class PgBouncerPooler {
  /// <summary>
  /// The pooler image by tag and digest, as <c>.github/ci-images.txt</c> pins it, so a test pulls the image CI approved
  /// and no other (round 10).
  /// </summary>
  internal const string IMAGE =
    "edoburu/pgbouncer:v1.26.1-p0@sha256:488422e38cff912895d0d65d8963fcd306e6ac589a724398b6eb8e294e94d624";

  internal const int PORT = 6432;

  /// <summary>
  /// How long the pooler's port may take to listen once its container runs. Testcontainers' default wait retries for an
  /// hour, each check a Docker exec with no timeout of its own (round 9).
  /// </summary>
  internal static readonly TimeSpan PortWait = TimeSpan.FromMinutes(2);

  /// <summary>How long starting the pooler may take in all, the image pull included.</summary>
  internal static readonly TimeSpan StartDeadline = TimeSpan.FromMinutes(3);

  /// <summary>
  /// Starts pgbouncer with one database, <paramref name="alias"/>, that reaches <paramref name="serverConnectionString"/>'s
  /// database under its own name, in transaction mode. Its port wait and its start, the image pull included, each have a
  /// deadline, and missing one fails with a <see cref="TimeoutException"/> that says which.
  /// </summary>
  /// <param name="serverConnectionString">The test's direct connection string.</param>
  /// <param name="alias">The database name clients ask the pooler for.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <param name="startDeadline">Overrides <see cref="StartDeadline"/>.</param>
  /// <returns>The started container; dispose it.</returns>
  internal static async Task<IContainer> StartAsync(
      string serverConnectionString, string alias, CancellationToken cancellationToken, TimeSpan? startDeadline = null) {
    var server = new NpgsqlConnectionStringBuilder(serverConnectionString);
    var ini = $"""
      [databases]
      {alias} = host=host.docker.internal port={server.Port} dbname={server.Database}

      [pgbouncer]
      listen_addr = 0.0.0.0
      listen_port = {PORT}
      auth_type = plain
      auth_file = /etc/pgbouncer/userlist.txt
      pool_mode = transaction
      ignore_startup_parameters = extra_float_digits,search_path
      """;
    var users = $"\"{server.Username}\" \"{server.Password}\"\n";
    var container = new ContainerBuilder(IMAGE)
      .WithExtraHost("host.docker.internal", "host-gateway")
      .WithResourceMapping(Encoding.UTF8.GetBytes(ini), "/etc/pgbouncer/pgbouncer.ini")
      .WithResourceMapping(Encoding.UTF8.GetBytes(users), "/etc/pgbouncer/userlist.txt")
      .WithPortBinding(PORT, assignRandomHostPort: true)
      .WithWaitStrategy(Wait.ForUnixContainer()
        .UntilInternalTcpPortIsAvailable(PORT, wait => wait.WithTimeout(PortWait)))
      .Build();
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var allowed = startDeadline ?? StartDeadline;
    deadline.CancelAfter(allowed);
    try {
      await container.StartAsync(deadline.Token);
    } catch (Exception e) when (e is OperationCanceledException or TimeoutException) {
      await container.DisposeAsync();
      throw new TimeoutException(
        $"pgbouncer ({IMAGE}) did not start within {allowed}, or its port "
        + $"{PORT} did not listen within {PortWait}: pulling the image, starting the container "
        + "or waiting for the port.", e);
    }
    return container;
  }

  /// <summary>
  /// A pooled Npgsql client of the alias, set up for a transaction-mode pooler as production is: no session reset on
  /// return to the pool, since the server connection behind it is not the client's to reset.
  /// </summary>
  /// <param name="serverConnectionString">The test's direct connection string, for its credentials.</param>
  /// <param name="pooler">The started pooler.</param>
  /// <param name="alias">The alias it serves.</param>
  /// <returns>The connection string.</returns>
  internal static string AliasedConnectionString(string serverConnectionString, IContainer pooler, string alias) =>
    new NpgsqlConnectionStringBuilder(serverConnectionString) {
      Host = pooler.Hostname,
      Port = pooler.GetMappedPublicPort(PORT),
      Database = alias,
      Pooling = true,
      NoResetOnClose = true,
    }.ConnectionString;
}
