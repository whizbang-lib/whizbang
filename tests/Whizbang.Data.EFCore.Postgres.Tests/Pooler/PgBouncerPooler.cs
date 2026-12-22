// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Pooler;

/// <summary>
/// A private pgbouncer in front of the shared test server, pooling in transaction mode as production does: each
/// transaction may reach a different server connection. Shared by every test that runs framework code through a
/// transaction-mode pooler (#2518, #2910).
/// </summary>
/// <remarks>
/// <para>
/// No resource reaper (#3274). Testcontainers starts one reaper per process under a name fixed for the process, and a
/// reaper whose start failed on a loaded Docker host stays created under that name: every later container of the process
/// that wanted it failed at once on the name, so one slow pooler start failed every pooler test after it, each in
/// milliseconds. A pooler is removed by Docker when its disposal stops it, and removed outright when its start fails.
/// </para>
/// <para>
/// Ready means a query through the alias reaches the server (#3274), not that the port listens: a pooler that is
/// listening but cannot log in to its server fails its start, naming the alias and the server's answer, rather than
/// handing the test a connection string whose every use fails without a cause.
/// </para>
/// </remarks>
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

  /// <summary>The startup parameters the default pooler ignores: <c>search_path</c> as well, so a client may send it.</summary>
  internal const string LENIENT_IGNORED_PARAMETERS = "extra_float_digits,search_path";

  /// <summary>
  /// The startup parameters Azure Database for PostgreSQL's built-in PgBouncer ignores by default: only
  /// <c>extra_float_digits</c>. Run on <see cref="AZURE_IMAGE"/>, a client that sends <c>search_path</c> at startup is
  /// refused with FATAL 08P01 "unsupported startup parameter: search_path", as Azure's pooler refuses it (#2947).
  /// </summary>
  internal const string AZURE_IGNORED_PARAMETERS = "extra_float_digits";

  /// <summary>
  /// A PgBouncer from before 1.26, by tag and digest as <c>.github/ci-images.txt</c> pins it. PgBouncer 1.26 accepts a
  /// <c>search_path</c> startup parameter whatever its configuration, so <see cref="IMAGE"/> cannot refuse it; 1.23 to
  /// 1.25 refuse it unless it is ignored or tracked, as Azure's built-in pooler does (#2947).
  /// </summary>
  internal const string AZURE_IMAGE =
    "edoburu/pgbouncer:v1.25.1-p0@sha256:4a8371e79d6627e74f553d0aaa8e4c5ace20e30034fb296e569b71c89c99e108";

  /// <summary>
  /// Starts pgbouncer with one database, <paramref name="alias"/>, that reaches <paramref name="serverConnectionString"/>'s
  /// database under its own name, in transaction mode, and returns once a query through the alias has answered. Its port
  /// wait and its start, the image pull and that first query included, each have a deadline, and missing one fails with a
  /// <see cref="TimeoutException"/> that says which. A query the server refuses fails with an
  /// <see cref="InvalidOperationException"/> naming the alias, whose inner exception is the server's answer.
  /// </summary>
  /// <param name="serverConnectionString">The test's direct connection string.</param>
  /// <param name="alias">The database name clients ask the pooler for.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <param name="startDeadline">Overrides <see cref="StartDeadline"/>.</param>
  /// <param name="ignoreStartupParameters">
  /// The pooler's <c>ignore_startup_parameters</c>; <see cref="LENIENT_IGNORED_PARAMETERS"/> by default, or
  /// <see cref="AZURE_IGNORED_PARAMETERS"/> (with <see cref="AZURE_IMAGE"/>) to refuse <c>search_path</c> as Azure's
  /// built-in pooler does.
  /// </param>
  /// <param name="image">The pooler image; <see cref="IMAGE"/> by default.</param>
  /// <returns>The started container; dispose it.</returns>
  internal static async Task<IContainer> StartAsync(
      string serverConnectionString, string alias, CancellationToken cancellationToken, TimeSpan? startDeadline = null,
      string ignoreStartupParameters = LENIENT_IGNORED_PARAMETERS, string image = IMAGE) {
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
      ignore_startup_parameters = {ignoreStartupParameters}
      """;
    var users = $"\"{server.Username}\" \"{server.Password}\"\n";
    var container = new ContainerBuilder(image)
      // #3274: no resource reaper (see the remarks); Docker removes the pooler when its disposal stops it.
      .WithCleanUp(false)
      .WithAutoRemove(true)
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
    string? id = null;
    container.Created += (_, _) => id = container.Id;
    try {
      await container.StartAsync(deadline.Token);
      await _queryThroughAsync(AliasedConnectionString(serverConnectionString, container, alias), deadline.Token);
    } catch (Exception e) when (e is OperationCanceledException or TimeoutException) {
      await _discardAsync(container, id);
      throw new TimeoutException(
        $"pgbouncer ({image}) did not start within {allowed}, or its port "
        + $"{PORT} did not listen within {PortWait}: pulling the image, starting the container, "
        + $"waiting for the port or the first query through '{alias}'.", e);
    } catch (NpgsqlException e) {
      await _discardAsync(container, id);
      throw new InvalidOperationException(
        $"pgbouncer ({image}) is listening, but a query through '{alias}' did not reach "
        + $"{server.Host}:{server.Port}/{server.Database}: {e.Message}", e);
    }
    return container;
  }

  /// <summary>The readiness signal: one query through the alias, on a connection of its own, answered.</summary>
  private static async Task _queryThroughAsync(string aliased, CancellationToken cancellationToken) {
    var unpooled = new NpgsqlConnectionStringBuilder(aliased) { Pooling = false }.ConnectionString;
    await using var connection = new NpgsqlConnection(unpooled);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT 1", connection);
    _ = await command.ExecuteScalarAsync(cancellationToken);
  }

  /// <summary>
  /// Disposes a pooler whose start failed, and removes it: disposal only stops it, and Docker's removal on stop does not
  /// reach a container that never ran. Docker answering that there is no such container means it is already gone.
  /// </summary>
  private static async Task _discardAsync(IContainer container, string? id) {
    await container.DisposeAsync();
    if (id is not null) {
      _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"rm -f {id}", CancellationToken.None);
    }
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
