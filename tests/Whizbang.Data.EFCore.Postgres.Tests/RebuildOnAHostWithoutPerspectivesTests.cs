// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A rebuild command reaching a service that hosts no perspectives (#2718). The perspective registry is generated only
/// for a host with at least one perspective, but the rebuild receptor is registered on every host, and an operator's
/// rebuild command is broadcast to every service. Such a host has nothing to rebuild and says so; it never throws for
/// the missing registry. No database: every dependency is an in-memory fake, and the registry is simply absent.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#a-service-with-no-perspectives</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PerspectiveRebuildRequestHandler.cs</code-under-test>
[Category("Shard1")]
public class RebuildOnAHostWithoutPerspectivesTests {
  [Test]
  public async Task ABroadcastRebuild_OnAHostWithNoPerspectives_LogsNothingToRebuild_AndDoesNotThrowAsync() {
    var (handler, rebuilder, log) = _hostWithoutPerspectives();

    await handler.HandleAsync(new RebuildPerspectiveCommand());

    await Assert.That(rebuilder.Calls).IsEqualTo(0)
      .Because("a host with no perspectives has nothing to rebuild");
    await Assert.That(log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("nothing to rebuild on this service")))
      .IsTrue()
      .Because("the host takes the same nothing-to-rebuild path a host with perspectives takes for a name it does not own");
  }

  [Test]
  public async Task ARebuildNamingAPerspective_OnAHostWithNoPerspectives_LogsNothingToRebuild_AndDoesNotThrowAsync() {
    var (handler, rebuilder, log) = _hostWithoutPerspectives();

    await handler.HandleAsync(new RebuildPerspectiveCommand(["Elsewhere.OrderSummary"], RebuildMode.InPlace,
      IncludeStreamIds: [Guid.Parse("019a2718-0000-7000-8000-000000000001")]));

    await Assert.That(rebuilder.Calls).IsEqualTo(0);
    await Assert.That(log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("nothing to rebuild on this service")))
      .IsTrue();
  }

  private static (PerspectiveRebuildRequestHandler Handler, CountingRebuilder Rebuilder, CapturingLogger Log) _hostWithoutPerspectives() {
    var rebuilder = new CountingRebuilder();
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRebuilder>(rebuilder);
    // No IPerspectiveRunnerRegistry: the generator emits none for a host without perspectives.
    var sp = services.BuildServiceProvider();
    var log = new CapturingLogger();
    return (new PerspectiveRebuildRequestHandler(sp.GetRequiredService<IServiceScopeFactory>(), log), rebuilder, log);
  }

  private sealed class CapturingLogger : ILogger {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
  }

  private sealed class CountingRebuilder : IPerspectiveRebuilder {
    public int Calls { get; private set; }

    private Task<RebuildResult> _count(string perspectiveName) {
      Calls++;
      return Task.FromResult(new RebuildResult(perspectiveName, 0, 0, TimeSpan.Zero, true, null));
    }

    public Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, CancellationToken ct = default) => _count(perspectiveName);
    public Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, CancellationToken ct = default) => _count(perspectiveName);
    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, CancellationToken ct = default) =>
      _count(perspectiveName);
    public Task<RebuildStatus?> GetRebuildStatusAsync(string perspectiveName, CancellationToken ct = default) =>
      Task.FromResult<RebuildStatus?>(null);
  }
}
