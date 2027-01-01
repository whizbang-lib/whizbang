// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

/// <summary>
/// The PostgreSQL server for the tests that wait for the cleanup horizon: one per test session, started by the first
/// test that asks for it and removed when the session ends, whose horizon only those tests move (#3257).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a server of their own.</b> A deleted row stays in a rewritten table until no transaction anywhere on the
/// server could still see it, so a test that proves a rewrite reclaims space waits for the server's cleanup horizon
/// to pass its delete (<see cref="TableBloat.WaitUntilTheDeletedRowsAreRemovableAsync"/>). The horizon is held by the
/// oldest running transaction in <em>any</em> database on the server. On the shared container that is every other
/// test of every test process on the machine, and during a full run one of them held a transaction long enough that
/// the wait gave up after a minute. The product was right (a rewrite that cannot reclaim stays queued); the test
/// depended on what other tests were doing.
/// </para>
/// <para>
/// <b>The superseded-row-version fence too.</b> After a rewrite, the schema pass waits for every writing transaction
/// older than it in any database of the server, because while one runs every new snapshot, an index build's included,
/// still sees the rows the rewrite superseded. On the shared container a full run held one past the wait's budget, and
/// the index built next met the old rendering. Its tests run here as well, and refuse any other server the same way.
/// </para>
/// <para>
/// <b>Gravity.</b> The server is started with the setting <see cref="SETTING"/> = <see cref="DEDICATED"/>, and the
/// horizon wait reads it from the connection it is given and refuses any other server, naming
/// <see cref="EFCoreTestBase.UsesTheCleanupHorizonServer"/>. A new test that waits for the horizon on the shared
/// container fails at once with what to do, rather than passing until a busy run.
/// </para>
/// <para>
/// <b>Cost.</b> One container and one migration of the run's template, paid only by a test process that runs such a
/// test; each test then copies the template, as on the shared container (<see cref="EFCoreSchemaTemplate"/>).
/// Durability is off for the same reason as on the shared container: nothing on it outlives the session.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/CleanupHorizonServerTests.cs</tests>
public static class CleanupHorizonServer {
  /// <summary>The server setting that marks this server; the horizon wait reads it.</summary>
  internal const string SETTING = "whizbang.cleanup_horizon";

  /// <summary>The value of <see cref="SETTING"/> on this server, and on no other.</summary>
  internal const string DEDICATED = "dedicated";

  private static readonly Lock _lock = new();
  private static readonly TemplateGate _started = new(_startAsync);
  private static readonly TemplateGate _template = new(_ensureTemplateAsync);
  private static DedicatedPostgresServer? _server;

  /// <summary>The server's connection string, starting it on the first call of the session.</summary>
  /// <param name="cancellationToken">Bounds this caller's wait, and the start when this caller begins it.</param>
  /// <returns>A connection string to the server's own database, as its superuser.</returns>
  internal static Task<string> ConnectionStringAsync(CancellationToken cancellationToken) => _started.GetAsync(cancellationToken);

  /// <summary>Creates a database for one test on this server, as a copy of the run's migrated template.</summary>
  /// <param name="namePrefix">A short prefix naming the fixture.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The database and its connection string.</returns>
  internal static async Task<PerTestDatabase> CreateDatabaseAsync(string namePrefix, CancellationToken cancellationToken) {
    var template = await _template.GetAsync(cancellationToken);
    var server = await ConnectionStringAsync(cancellationToken);
    return await EFCoreSchemaTemplate.CreateCopyAsync(server, template, namePrefix, cancellationToken);
  }

  /// <summary>Drops a database <see cref="CreateDatabaseAsync"/> made; never fails the test.</summary>
  /// <param name="name">The database name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the database is gone or the attempt is abandoned.</returns>
  internal static async Task DropDatabaseAsync(string name, CancellationToken cancellationToken) {
    var server = await ConnectionStringAsync(cancellationToken);
    await PerTestDatabaseFactory.DropFromServerAsync(server, name, cancellationToken);
  }

  /// <summary>
  /// Throws unless <paramref name="conn"/> is on this server, which the server itself says through <see cref="SETTING"/>.
  /// Call it before any wait on the cleanup horizon; <c>TestIsolation/CleanupHorizonSourceGuardTests</c> fails for a test
  /// file that reads the horizon without it.
  /// </summary>
  /// <param name="conn">An open connection the caller is about to wait on.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task that completes when the connection is known to be on this server.</returns>
  /// <remarks>
  /// A wait on the horizon can only be as reliable as the server's horizon is the caller's own. On the shared container
  /// it is every test's, in every database and every test process on the machine, and a full run once held it past the
  /// wait's minute. So no such wait runs there at all: a test that needs one fails at once, saying what to do, rather
  /// than passing until a busy run.
  /// </remarks>
  internal static async Task RefuseAnyOtherServerAsync(NpgsqlConnection conn, CancellationToken ct) {
    await using var which = conn.CreateCommand();
    which.CommandText = $"SELECT current_setting('{SETTING}', true)";
    if (await which.ExecuteScalarAsync(ct) as string == DEDICATED) {
      return;
    }
    throw new InvalidOperationException(
      "Waiting on the server's cleanup horizon, which the oldest transaction in any database on the server holds "
      + "back, runs only on the cleanup-horizon server, never on the shared container (#3257). In an EFCoreTestBase "
      + $"class, override {nameof(EFCoreTestBase.UsesTheCleanupHorizonServer)} to return true; elsewhere, create the "
      + $"database with {nameof(CleanupHorizonServer)}.{nameof(CreateDatabaseAsync)}.");
  }

  /// <summary>Removes the server when the test session ends, if a test started it.</summary>
  /// <returns>A task that completes when the container is gone.</returns>
  [After(TestSession)]
  public static async Task StopAsync() {
    DedicatedPostgresServer? server;
    lock (_lock) {
      server = _server;
      _server = null;
    }
    if (server is not null) {
      await server.DisposeAsync();
    }
  }

  private static async Task<string> _startAsync(CancellationToken cancellationToken) {
    var server = await DedicatedPostgresServer.StartAsync(cancellationToken,
      $"{SETTING}={DEDICATED}",
      // As the shared container: room for the project's parallel limit, and no waiting on a disk nothing outlives.
      "max_connections=500", "fsync=off", "synchronous_commit=off", "full_page_writes=off");
    lock (_lock) {
      _server = server;
    }
    return server.ConnectionString;
  }

  private static async Task<string> _ensureTemplateAsync(CancellationToken cancellationToken) =>
    await EFCoreSchemaTemplate.EnsureRunTemplateOnServerAsync(await ConnectionStringAsync(cancellationToken), cancellationToken);
}
