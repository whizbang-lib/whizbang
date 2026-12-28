// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Core.Workers;
using Whizbang.Testing.Async;

namespace Whizbang.Core.Component.Tests.RunControl;

/// <summary>
/// #3337: a host says an unobserved task exception once. The runtime raises the event for the whole process, and a host
/// has two listeners for it, <see cref="UnobservedExceptionDiagnostics"/> and the exit path
/// (<see cref="WhizbangInstanceExit"/>), which each logged it at Error, so one fault read as two. A host with only one
/// of them still says it, and several hosts in one process each say it once.
/// </summary>
/// <remarks>
/// Each test abandons a real faulted task whose message is unique, and counts the Error entries that carry it: another
/// test's abandoned task may be reported meanwhile, to every live host.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/RunControl/WhizbangInstanceExit.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/UnobservedExceptionDiagnostics.cs</code-under-test>
/// <docs>operations/startup/instance-exits#a-crash-on-any-thread</docs>
[Category("Component")]
[Category("RunControl")]
public class UnobservedTaskReportedOnceTests {
  [Test]
  public async Task AHostWithBothListeners_SaysAnUnobservedTaskOnceAsync() {
    await using var host = TestHost.WithTheWorkerPipeline();
    host.Start();

    var marker = _abandonAFaultedTask();

    var entry = await Assert.That(host.ErrorsAbout(marker)).HasSingleItem()
      .Because("one fault is one Error entry, whichever of the host's listeners writes it");
    await Assert.That(entry!.Id).IsEqualTo(WhizbangInstanceExit.UnobservedTaskEventId)
      .Because("the entry has the same event id in every host, so a filter on it keeps working");
  }

  [Test]
  public async Task AHostWithOnlyTheExitPath_SaysAnUnobservedTaskOnceAsync() {
    await using var host = TestHost.With(services => services.TryAddWhizbangInstanceExit());
    host.Start();

    var marker = _abandonAFaultedTask();

    var entry = await Assert.That(host.ErrorsAbout(marker)).HasSingleItem()
      .Because("a host without the worker pipeline has no diagnostics, so its exit path says it");
    await Assert.That(entry!.Id).IsEqualTo(WhizbangInstanceExit.UnobservedTaskEventId);
  }

  [Test]
  public async Task AHostWithOnlyTheDiagnostics_SaysAnUnobservedTaskOnceAsync() {
    await using var host = TestHost.With(services => {
      services.AddOptions<UnobservedExceptionDiagnosticsOptions>();
      services.AddSingleton<UnobservedExceptionDiagnostics>();
    });
    host.Services.GetRequiredService<UnobservedExceptionDiagnostics>();

    var marker = _abandonAFaultedTask();

    await Assert.That(host.ErrorsAbout(marker)).Count().IsEqualTo(1);
  }

  [Test]
  public async Task SeveralHostsInOneProcess_EachSayAnUnobservedTaskOnceAsync() {
    await using var first = TestHost.WithTheWorkerPipeline();
    await using var second = TestHost.WithTheWorkerPipeline();
    await using var exitPathOnly = TestHost.With(services => services.TryAddWhizbangInstanceExit());
    first.Start();
    second.Start();
    exitPathOnly.Start();

    var marker = _abandonAFaultedTask();

    await Assert.That(first.ErrorsAbout(marker)).Count().IsEqualTo(1);
    await Assert.That(second.ErrorsAbout(marker)).Count().IsEqualTo(1);
    await Assert.That(exitPathOnly.ErrorsAbout(marker)).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AHostWithBothListeners_StillTakesTheExitPathOnACrashAsync() {
    var events = new WhizbangInstanceExitCrashTests.FakeCrashEvents();
    var exitCodes = new WhizbangInstanceExitTests.RecordingExitCode();
    await using var host = TestHost.With(services => {
      services.AddSingleton<IProcessCrashEvents>(events);
      services.AddSingleton<IProcessExitCode>(exitCodes);
      services.AddOptions<UnobservedExceptionDiagnosticsOptions>();
      services.AddSingleton<UnobservedExceptionDiagnostics>();
      services.TryAddWhizbangInstanceExit();
    });
    host.Start();
    var failure = new InvalidOperationException("a background thread failed");

    await Assert.That(events.UnhandledSubscribers).IsEqualTo(1);
    await Task.Run(() => events.Crash(failure));

    await Assert.That(host.Services.GetRequiredService<IWhizbangInstanceExit>().Cause).IsEqualTo(ExitCause.Crash)
      .Because("leaving unobserved tasks to the diagnostics changes nothing about a crash");
    await Assert.That(exitCodes.Codes).IsEquivalentTo([1]);
    await Assert.That(host.Collector.GetSnapshot().Single(e => e.Id == WhizbangInstanceExit.ExitEventId).Exception).IsSameReferenceAs(failure);
    await Assert.That(events.UnhandledSubscribers).IsEqualTo(0).Because("the completed exit gives the events back");
    await Assert.That(events.UnobservedSubscribers).IsEqualTo(0);
  }

  // ─────────────────────────────────────────────────────────────────────────

  /// <summary>
  /// Abandons a faulted task and has the runtime report it. The task is made on a thread that has ended before the
  /// collection, so nothing still holds it, and the event is raised from the finalizer the collection waits for: when
  /// this returns, every live host has logged it.
  /// </summary>
  private static string _abandonAFaultedTask() {
    var marker = $"WhizbangUnobservedOnce-{Guid.NewGuid():N}";
    var abandoning = new Thread(() => _ = Task.FromException(new InvalidOperationException(marker)));
    abandoning.Start();
    abandoning.Join();
    ReleaseCheck.Collect();
    return marker;
  }

  /// <summary>One host's container and its log. Disposing it ends its listening, as the end of its process would.</summary>
  private sealed class TestHost : IAsyncDisposable {
    private readonly ServiceProvider _services;
    private readonly DetachableCrashEvents _crashEvents = new();

    private TestHost(Action<IServiceCollection> configure) {
      var services = new ServiceCollection();
      services.AddLogging(b => b.AddProvider(new FakeLoggerProvider(Collector)));
      configure(services);
      if (!services.Any(s => s.ServiceType == typeof(IProcessCrashEvents) && s.ImplementationInstance is not ProcessCrashEvents)) {
        services.AddSingleton<IProcessCrashEvents>(_crashEvents);
      }
      _services = services.BuildServiceProvider();
    }

    public FakeLogCollector Collector { get; } = new();
    public IServiceProvider Services => _services;

    public static TestHost With(Action<IServiceCollection> configure) => new(configure);

    /// <summary>The registration every service with workers makes, which brings both listeners.</summary>
    public static TestHost WithTheWorkerPipeline() => new(services => {
      services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
      services.TryAddWhizbangDefaults();
      services.AddWhizbangWorkers();
    });

    /// <summary>
    /// What a starting host does: its lifecycle starts the exit path before any hosted service, and the diagnostics' own
    /// warm-up service, where one is registered, then resolves it.
    /// </summary>
    public void Start() {
      _services.GetRequiredService<IWhizbangInstanceExit>().OnHostStarting();
      _services.GetService<UnobservedExceptionDiagnostics>();
    }

    public IReadOnlyList<FakeLogRecord> ErrorsAbout(string marker) =>
      [.. Collector.GetSnapshot().Where(e => e.Level == LogLevel.Error
        && e.Exception?.ToString().Contains(marker, StringComparison.Ordinal) == true)];

    public ValueTask DisposeAsync() {
      _crashEvents.Detach();
      return _services.DisposeAsync();
    }
  }

  /// <summary>The process's own unobserved-task event, given back when the test's host ends without an exit.</summary>
  private sealed class DetachableCrashEvents : IProcessCrashEvents {
    private readonly List<EventHandler<UnobservedTaskExceptionEventArgs>> _unobserved = [];

    public event EventHandler<UnhandledExceptionEventArgs> UnhandledException {
      add {
        // nothing: the test raises no crash through the process
      }
      remove {
        // nothing was added
      }
    }

    public event EventHandler<UnobservedTaskExceptionEventArgs> UnobservedTaskException {
      add {
        _unobserved.Add(value);
        ProcessCrashEvents.Instance.UnobservedTaskException += value;
      }
      remove => ProcessCrashEvents.Instance.UnobservedTaskException -= value;
    }

    public void Detach() => _unobserved.ForEach(handler => ProcessCrashEvents.Instance.UnobservedTaskException -= handler);
  }
}
