// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// Schema initialization gives the context back its own command timeout from a <c>finally</c> block, so a failure to do
/// so must not replace the pass's outcome; it must not vanish either (#3220): the reset is logged with what failed.
/// </summary>
/// <docs>data/turnkey-initialization#multi-instance</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/SchemaContextCommandTimeout.cs</code-under-test>
[Category("Unit")]
[Category("Shard1")]
public class SchemaContextCommandTimeoutTests {
  // No connection is ever opened: the facade is all the reset touches.
  // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
  private static WorkCoordinationDbContext _context() =>
    new(new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql("Host=unused.invalid;Database=unused")
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  [Test]
  public async Task Reset_ClearsTheContextsCommandTimeoutAsync() {
    await using var context = _context();
    context.Database.SetCommandTimeout(TimeSpan.FromSeconds(600));
    var logger = new RecordingLogger();

    SchemaContextCommandTimeout.Reset(context.Database, logger, "tenant_a");

    await Assert.That(context.Database.GetCommandTimeout()).IsNull();
    await Assert.That(logger.Entries).IsEmpty();
  }

  [Test]
  public async Task Reset_ThatFails_IsLoggedWithWhatFailed_AndDoesNotThrowAsync() {
    var context = _context();
    var database = context.Database;
    await context.DisposeAsync();
    var logger = new RecordingLogger();

    SchemaContextCommandTimeout.Reset(database, logger, "tenant_a");

    var entry = logger.Entries.Single();
    await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(entry.Exception).IsTypeOf<ObjectDisposedException>()
      .Because("the log carries the failure itself, so whoever reads it sees why the timeout was not reset");
    await Assert.That(entry.Message).Contains("tenant_a").And.Contains("command timeout");
  }

  [Test]
  public async Task Reset_ThatFails_WithNoLogger_DoesNotThrowAsync() {
    var context = _context();
    var database = context.Database;
    await context.DisposeAsync();

    var reset = () => SchemaContextCommandTimeout.Reset(database, null, "tenant_a");

    await Assert.That(reset).ThrowsNothing();
  }

  private sealed class RecordingLogger : ILogger {
    public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      => Entries.Enqueue((logLevel, formatter(state, exception), exception));
  }
}
