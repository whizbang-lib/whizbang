// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;
using Whizbang.Core.Unit.Dispatcher.Tests.Generated;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// Characterizes what a cycle of local cascades does today: receptor A returns a message receptor B
/// handles, and B returns a message A handles. Each pass runs nested inside the previous one, and
/// nothing warns about or limits the depth. The cycle here ends itself after a fixed number of passes.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
[Category("Dispatcher")]
[NotInParallel("LocalCascadeCycle")]
public class DispatcherLocalCascadeCycleTests {
  private const int PASSES = 40;

  public record CyclePingEvent([property: StreamId] Guid Id, int Pass) : IEvent;

  public record CyclePongEvent([property: StreamId] Guid Id, int Pass) : IEvent;

  private static readonly List<int> _stackDepthByPass = [];

  /// <summary>Receptor A: handles a ping and returns a pong to local receptors, until the last pass.</summary>
  public class CyclePingReceptor : IReceptor<CyclePingEvent, Routed<CyclePongEvent>[]> {
    public ValueTask<Routed<CyclePongEvent>[]> HandleAsync(CyclePingEvent message, CancellationToken cancellationToken = default) {
      _stackDepthByPass.Add(new StackTrace().FrameCount);
      return ValueTask.FromResult<Routed<CyclePongEvent>[]>(
        message.Pass >= PASSES ? [] : [Route.LocalNoPersist(new CyclePongEvent(message.Id, message.Pass))]);
    }
  }

  /// <summary>Receptor B: handles a pong and returns the next ping to local receptors.</summary>
  public class CyclePongReceptor : IReceptor<CyclePongEvent, Routed<CyclePingEvent>> {
    public ValueTask<Routed<CyclePingEvent>> HandleAsync(CyclePongEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(Route.LocalNoPersist(new CyclePingEvent(message.Id, message.Pass + 1)));
  }

  private sealed class WarningSink(List<string> sink) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new SinkLogger(sink);
    public void Dispose() {
      // The sink is owned by the test.
    }

    private sealed class SinkLogger(List<string> sink) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        if (logLevel >= LogLevel.Warning) {
          sink.Add(formatter(state, exception));
        }
      }
    }
  }

  [Test]
  public async Task LocalCycle_RunsEveryPassNestedInThePreviousOne_WithNoWarningOrLimitAsync() {
    _stackDepthByPass.Clear();
    var warnings = new List<string>();
    var services = new ServiceCollection();
    services.AddLogging(b => {
      b.SetMinimumLevel(LogLevel.Warning);
      b.AddProvider(new WarningSink(warnings));
    });
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    await using var provider = services.BuildServiceProvider();
    var dispatcher = provider.GetRequiredService<IDispatcher>();

    await dispatcher.CascadeMessageAsync(new CyclePingEvent(Guid.CreateVersion7(), 0), sourceEnvelope: null, DispatchModes.LocalNoPersist);

    // Every pass ran before the first dispatch returned: the chain is awaited inside it.
    await Assert.That(_stackDepthByPass).Count().IsEqualTo(PASSES + 1);
    // Each pass ran on a deeper call stack than the one before it: the cascade recurses, it does not loop.
    for (var pass = 1; pass < _stackDepthByPass.Count; pass++) {
      await Assert.That(_stackDepthByPass[pass]).IsGreaterThan(_stackDepthByPass[pass - 1])
        .Because($"pass {pass} runs nested inside pass {pass - 1}");
    }
    // Nothing warned: the default chain warning threshold (10) was passed four times over.
    await Assert.That(warnings.Where(w => w.Contains("depth", StringComparison.OrdinalIgnoreCase)
      || w.Contains("chain", StringComparison.OrdinalIgnoreCase)
      || w.Contains("loop", StringComparison.OrdinalIgnoreCase)
      || w.Contains("cycle", StringComparison.OrdinalIgnoreCase))).IsEmpty();
  }
}
