// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Interfaces;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// How many tests of this project run at once (#2725), applied to every test by the assembly attribute in
/// <c>AssemblyInfo.cs</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every test shares one PostgreSQL container (<see cref="Whizbang.Testing.Containers.SharedPostgresContainer"/>) and
/// owns a database on it, so what tests share is the container's capacity, and this is sized to it. The container allows
/// <c>max_connections=500</c>, and every test process on a machine shares it: two build-server slots (a Dapper run beside
/// an EF Core shard, say), or a CI leg alone on its runner.
/// </para>
/// <para>
/// The budget is the EF Core project's (<c>EFCorePostgresParallelism</c>, measured there): 20 connections per running
/// test, two processes sharing a container, and 100 left for the server and other setup, so 8 x 20 x 2 + 100 = 420 of
/// 500. <c>TestIsolation/ParallelismPolicyGuardTests</c> checks that sum against the live container. Eight rather than
/// more because the tests wait on PostgreSQL, which runs on the same machine; TUnit's own default is eight tests per
/// processor.
/// </para>
/// <para>
/// A test's setup is a copy of the migrated schema template (<see cref="DapperSchemaTemplate"/>), so it holds only the
/// admin connection that creates its copy. The template build holds two more (the lock and the build), once per process.
/// </para>
/// </remarks>
public sealed class PostgresContainerLimit : IParallelLimit {
  /// <summary>The most tests of this project that run at the same time in one process.</summary>
  public const int MAX_CONCURRENT_TESTS = 8;

  /// <summary>
  /// The connections one test may hold at its peak: its own connections, the hosts and workers it starts, and the
  /// admin connection that creates and drops its database. The EF Core project's budget, which was measured.
  /// <see cref="PostgresTestBase"/> caps each test's pool at it, so a test with more concurrent calls than that waits
  /// for a connection of its own instead of taking the other tests' share of the container (#3175).
  /// </summary>
  public const int CONNECTIONS_PER_TEST = 20;

  /// <inheritdoc />
  public int Limit => MAX_CONCURRENT_TESTS;
}
