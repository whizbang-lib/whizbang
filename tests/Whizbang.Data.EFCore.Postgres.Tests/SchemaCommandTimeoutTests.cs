// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

#pragma warning disable CA1707 // Test method names use underscores by convention

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Schema initialization takes its command timeout from the initialization connection string
/// (<c>ConnectionStrings:&lt;name&gt;-init</c>) when that string sets one, and otherwise keeps its own
/// ten minutes: a table rewrite legitimately runs far longer than an ordinary command, so an
/// application's short query timeout must never reach it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/SchemaCommandTimeout.cs</code-under-test>
[Category("Shard3")]
public class SchemaCommandTimeoutTests {
  [Test]
  [Arguments("Host=db;Command Timeout=900", 900)]
  [Arguments("Host=db;CommandTimeout=1200", 1200)]
  [Arguments("Host=db;command timeout=45", 45)]
  [Arguments("Host=db;Command Timeout=0", 0)]
  public async Task AnInitStringThatSetsATimeout_DecidesItAsync(string initConnectionString, int expected) {
    await Assert.That(SchemaCommandTimeout.Resolve(initConnectionString)).IsEqualTo(expected);
  }

  [Test]
  [Arguments(null)]
  [Arguments("")]
  [Arguments("Host=db;Port=5432")]
  [Arguments("Host=db;Command Timeout=soon")]
  [Arguments("Host=db;Command Timeout=-5")]
  [Arguments("not a connection string")]
  public async Task OtherwiseTheSchemaKeepsItsOwnTenMinutesAsync(string? initConnectionString) {
    await Assert.That(SchemaCommandTimeout.Resolve(initConnectionString)).IsEqualTo(600);
  }

  [Test]
  public async Task ScopeTo_PropagatesToCommandsAndRestoresPreviousBudgetAsync() {
    await Assert.That(SchemaCommandTimeout.Current).IsEqualTo(SchemaCommandTimeout.DEFAULT_SECONDS);

    using (var outer = SchemaCommandTimeout.ScopeTo(120)) {
      await Assert.That(SchemaCommandTimeout.Current).IsEqualTo(120);
      await using var outerCommand = new WhizbangNpgsqlCommand("SELECT 1", null);
      await Assert.That(outerCommand.CommandTimeout).IsEqualTo(120);

      using (SchemaCommandTimeout.ScopeTo(5)) {
        await Assert.That(SchemaCommandTimeout.Current).IsEqualTo(5);
        await using var innerCommand = new WhizbangNpgsqlCommand("SELECT 1", null);
        await Assert.That(innerCommand.CommandTimeout).IsEqualTo(5);
      }

      await Assert.That(SchemaCommandTimeout.Current).IsEqualTo(120);
      outer.Dispose();
      await Assert.That(SchemaCommandTimeout.Current).IsEqualTo(SchemaCommandTimeout.DEFAULT_SECONDS);
    }

    await Assert.That(SchemaCommandTimeout.Current).IsEqualTo(SchemaCommandTimeout.DEFAULT_SECONDS);
  }

  [Test]
  public async Task ScopeTo_NegativeSeconds_ThrowsArgumentOutOfRangeExceptionAsync() {
    await Assert.That(() => SchemaCommandTimeout.ScopeTo(-1)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Apply_SetsCurrentSchemaBudgetOnCommandAsync() {
    await using var cmd = new WhizbangNpgsqlCommand("SELECT 1", null) { CommandTimeout = 30 };
    var returned = SchemaCommandTimeout.Apply(cmd);
    await Assert.That(returned).IsSameReferenceAs(cmd);
    await Assert.That(cmd.CommandTimeout).IsEqualTo(SchemaCommandTimeout.DEFAULT_SECONDS);

    using (SchemaCommandTimeout.ScopeTo(45)) {
      SchemaCommandTimeout.Apply(cmd);
      await Assert.That(cmd.CommandTimeout).IsEqualTo(45);
    }
  }
}
