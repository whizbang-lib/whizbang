// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Data;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Sqlite;

namespace Whizbang.Data.Tests;

/// <summary>
/// The Dapper stores take no executor (#3150): every statement runs as a <see cref="DbStatement"/> (a driver chooses its
/// command by overriding <c>CreateStatement</c>), and the executor they once took, which mapped with Dapper's runtime
/// mapper that native AOT cannot run, is gone. Reflection over the compiled assemblies, so a type or a constructor
/// parameter that came back would fail here.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Custom/DapperEventStoreBase.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Custom/DapperSequenceProviderBase.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Custom/DapperRequestResponseStoreBase.cs</code-under-test>
public sealed class DapperStoreConstructionTests {
  [Test]
  public async Task TheExecutorTypes_AreGoneAsync() {
    await Assert.That(typeof(IDbConnectionFactory).Assembly.GetType("Whizbang.Core.Data.IDbExecutor")).IsNull();
    await Assert.That(typeof(DbStatement).Assembly.GetType("Whizbang.Data.Dapper.Custom.DapperDbExecutor")).IsNull();
  }

  [Test]
  public async Task NoStoreConstructor_TakesAnExecutorAsync() {
    Type[] stores = [
      typeof(DapperEventStoreBase), typeof(DapperSequenceProviderBase), typeof(DapperRequestResponseStoreBase),
      typeof(DapperSqliteEventStore), typeof(DapperSqliteSequenceProvider), typeof(DapperSqliteRequestResponseStore),
    ];
    var parameters = stores
#pragma warning disable S3011 // The base stores' constructors are protected: reading their parameters is the check.
      .SelectMany(store => store.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
#pragma warning restore S3011
      .SelectMany(constructor => constructor.GetParameters())
      .Select(parameter => parameter.ParameterType.Name)
      .ToList();

    await Assert.That(parameters).IsNotEmpty();
    await Assert.That(parameters).DoesNotContain("IDbExecutor");
  }
}
