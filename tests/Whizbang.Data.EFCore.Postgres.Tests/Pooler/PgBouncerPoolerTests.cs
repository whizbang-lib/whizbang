// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using DotNet.Testcontainers.Containers;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Pooler;

/// <summary>
/// The pooler fixture itself (#3274). It depends on nothing a loaded Docker host can leave broken for the rest of the
/// process, and it returns only once a query through its alias reaches the server; a pooler that cannot do that fails
/// its start, naming why, instead of handing every later step a connection that fails without a cause.
/// </summary>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/Pooler/PgBouncerPooler.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
[NotInParallel("pgbouncer-fixture")] // one case holds this process's reaper name, which the other must not meet
public class PgBouncerPoolerTests : EFCoreTestBase {
  private const string ALIAS = "fixture_alias";

  /// <summary>
  /// #3274: Testcontainers starts one resource reaper per process, under a name fixed for the process. A reaper whose
  /// start failed under load stays created under that name, so every later container of the process that wanted it
  /// failed at once with a name conflict: the first pooler test of a loaded shard ran long, and every other one failed
  /// in milliseconds. A pooler needs no reaper: it is removed when it is disposed.
  /// </summary>
  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task APooler_Starts_WhenThisProcessesResourceReaperCannotAsync(CancellationToken cancellationToken) {
    var reaperName = $"testcontainers-ryuk-{ResourceReaper.DefaultSessionId:D}";
    var squatter = await ProcessRunner.RunAsync(
      DockerExecutable.PathOrThrow, $"create --name {reaperName} {PgBouncerPooler.IMAGE}", cancellationToken);
    try {
      await Assert.That(squatter.ExitCode).IsEqualTo(0)
        .Because($"no reaper of this process exists, since nothing in this test process starts one: {squatter.StandardError}");

      await using var pooler = await PgBouncerPooler.StartAsync(ConnectionString, ALIAS, cancellationToken);

      await Assert.That(await _selectOneThroughAsync(pooler, cancellationToken)).IsEqualTo(1);
    } finally {
      _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"rm -f {reaperName}", CancellationToken.None);
    }
  }

  /// <summary>
  /// #3274: a listening port is not a working pooler. The start returns once a query through the alias reaches the
  /// server; a pooler that cannot log in to its server fails the start, naming the alias and the server's answer.
  /// </summary>
  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task APoolerThatCannotReachItsServer_FailsItsStart_NamingTheAliasAndTheCauseAsync(CancellationToken cancellationToken) {
    var refused = new NpgsqlConnectionStringBuilder(ConnectionString) { Password = "not-the-password" }.ConnectionString;

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(
      async () => await PgBouncerPooler.StartAsync(refused, ALIAS, cancellationToken));

    await Assert.That(failure!.Message).Contains(ALIAS).And.Contains(PgBouncerPooler.IMAGE);
    await Assert.That(failure.InnerException).IsAssignableTo<NpgsqlException>()
      .Because("the server's own answer is the cause, kept for whoever reads the failure");
  }

  /// <summary>
  /// #3306: one bound per start. The pooler had a three-minute deadline of its own and a two-minute port wait inside it,
  /// while every other container start has the standard deadline; on a loaded build server two pooler tests failed at
  /// three minutes. Its start now has the standard deadline, and its port wait is bounded by the start's own deadline.
  /// </summary>
  [Test]
  public async Task ThePoolersStart_HasTheStandardDeadlineAsync() =>
    await Assert.That(PgBouncerPooler.StartDeadline).IsEqualTo(ReaperFreeContainers.DefaultStartDeadline);

  /// <summary>
  /// The readiness query has no limit of its own either. The client's default of 15 seconds to connect ran out on a
  /// loaded build server and failed the start while most of its deadline was left.
  /// </summary>
  [Test]
  public async Task TheReadinessQuery_IsBoundedOnlyByTheStartsDeadlineAsync() {
    var readiness = new NpgsqlConnectionStringBuilder(
      PgBouncerPooler.ReadinessConnectionString("Host=pooler;Database=alias;Timeout=15;Command Timeout=30"));

    await Assert.That(readiness.Timeout).IsEqualTo(0).Because("zero waits until the start's deadline cancels it");
    await Assert.That(readiness.CommandTimeout).IsEqualTo(0).Because("and so does the query itself");
    await Assert.That(readiness.Pooling).IsFalse();
  }

  private async Task<int> _selectOneThroughAsync(IContainer pooler, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(PgBouncerPooler.AliasedConnectionString(ConnectionString, pooler, ALIAS));
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT 1", connection);
    return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
  }
}
