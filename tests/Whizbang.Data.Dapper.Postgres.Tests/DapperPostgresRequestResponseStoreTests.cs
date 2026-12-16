// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Testing.Contracts;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Integration tests for DapperPostgresRequestResponseStore using PostgreSQL.
/// Inherits all contract tests from RequestResponseStoreContractTests.
/// Each test gets its own isolated PostgreSQL container for parallel execution.
/// </summary>
[InheritsTests]
public sealed class DapperPostgresRequestResponseStoreTests : RequestResponseStoreContractTests {
  private PostgresTestBase _testBase = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    _testBase = new TestFixture();
    await _testBase.SetupAsync();
  }

  [After(Test)]
  public async Task CleanupAsync() {
    if (_testBase != null) {
      await _testBase.TeardownAsync();
    }
  }

  protected override Task<IRequestResponseStore> CreateStoreAsync() {
    var jsonOptions = JsonOptionsHelper.CreateOptions();
    // #3136: an executor that fails every call, so a statement that still reached it fails here, not in a native service.
    var store = new DapperPostgresRequestResponseStore(_testBase.ConnectionFactory, new RefusingDbExecutor(), jsonOptions);
    return Task.FromResult<IRequestResponseStore>(store);
  }

  private sealed class TestFixture : PostgresTestBase;
}
