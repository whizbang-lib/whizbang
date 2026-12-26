// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Testing.Async;

namespace Whizbang.Core.Tests.Observability;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// v0.651 release/v0.651.0-alpha.1 — locks the
/// <see cref="UnobservedExceptionDiagnostics"/> contract:
///
/// <list type="bullet">
/// <item><description>Every live instance subscribes for itself and logs through
/// its own logger, so each host in a process sees the unobserved exceptions, and
/// disposing one host leaves the others logging (#3202).</description></item>
/// <item><description>An abandoned <see cref="Task"/> that throws AND is
/// GC-finalized triggers the handler, which logs at Error level and calls
/// <c>SetObserved</c> so the runtime stops tracking the exception.</description></item>
/// <item><description>The
/// <see cref="UnobservedExceptionDiagnosticsOptions.FirstChanceExceptionTypeAllowList"/>
/// filter narrows first-chance logging to specific exception types; an
/// empty/null allow-list matches all (non-OCE) types.</description></item>
/// <item><description><see cref="UnobservedExceptionDiagnostics.Dispose"/>
/// unsubscribes that instance's handlers and nobody else's.</description></item>
/// </list>
/// </summary>
/// <docs>operations/dead-letter-queue/internal-dlq</docs>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class UnobservedExceptionDiagnosticsTests {

  // --- fakes ---

  private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

  private sealed class CapturingLogger<T> : ILogger<T> {
    private readonly List<LogEntry> _entries = [];

    /// <summary>Runs on the logging thread after each entry is recorded.</summary>
    public Action? OnLog { get; set; }

    /// <summary>The entries so far; the unobserved event logs from the finalizer thread, so reads take the same lock.</summary>
    public List<LogEntry> Snapshot() {
      lock (_entries) {
        return [.. _entries];
      }
    }

    /// <summary>How many entries carry an exception with the marker.</summary>
    public int CountOf(string marker) =>
      Snapshot().Count(e => e.Exception?.ToString().Contains(marker, StringComparison.Ordinal) == true);

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_entries) {
        _entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
      }
      OnLog?.Invoke();
    }
  }

  private sealed class NullScope : IDisposable {
    public static readonly NullScope Instance = new();
    public void Dispose() { }
  }

  // --- tests ---

  /// <summary>
  /// #3202: two hosts in one process each see an unobserved exception, each through its own logger. Only the first
  /// host used to be subscribed, so the second host's log never showed one.
  /// </summary>
  [Test]
  public async Task UnobservedTaskException_WithTwoLiveHosts_IsLoggedByEachOnceAsync() {
    var firstLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var secondLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions());
    using var first = new UnobservedExceptionDiagnostics(firstLogger, options);
    using var second = new UnobservedExceptionDiagnostics(secondLogger, options);

    var marker = _raiseUnobservedException();

    await Assert.That(firstLogger.CountOf(marker)).IsEqualTo(1);
    await Assert.That(secondLogger.CountOf(marker)).IsEqualTo(1)
      .Because("the second host is alive, so its own log carries the exception too");
  }

  /// <summary>
  /// #3202: the first host to start is disposed while a second one runs. Unobserved exceptions used to go unlogged from
  /// then on, because the first host's subscription was the only one.
  /// </summary>
  [Test]
  public async Task Dispose_OfTheFirstHost_LeavesTheOthersLoggingAsync() {
    var firstLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var secondLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions());
    var first = new UnobservedExceptionDiagnostics(firstLogger, options);
    using var second = new UnobservedExceptionDiagnostics(secondLogger, options);
    first.Dispose();

    var marker = _raiseUnobservedException();

    await Assert.That(secondLogger.CountOf(marker)).IsEqualTo(1)
      .Because("disposing one host must not silence another");
    await Assert.That(firstLogger.CountOf(marker)).IsEqualTo(0)
      .Because("a disposed host's logger is not written to");
  }

  /// <summary>
  /// First-chance logging is each host's own setting: the host that turned it on logs, whichever host started first,
  /// and the one that left it off does not.
  /// </summary>
  [Test]
  public async Task FirstChanceException_IsLoggedByTheHostThatEnabledIt_WhicheverStartedFirstAsync() {
    var offLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var onLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    using var off = new UnobservedExceptionDiagnostics(offLogger, Options.Create(new UnobservedExceptionDiagnosticsOptions()));
    using var on = new UnobservedExceptionDiagnostics(onLogger, Options.Create(new UnobservedExceptionDiagnosticsOptions {
      EnableFirstChanceExceptionLogging = true,
      FirstChanceExceptionTypeAllowList = [typeof(FirstChanceMarkerException).FullName!],
    }));

    var marker = _throwAndCatchFirstChance();

    await Assert.That(onLogger.CountOf(marker)).IsEqualTo(1);
    await Assert.That(offLogger.CountOf(marker)).IsEqualTo(0);
  }

  /// <summary>
  /// An event already being delivered keeps the handlers it started with, so a host disposed during the delivery is
  /// still called. Its logger may already be gone, so the disposed instance logs nothing. The first host's logger
  /// disposes the second host here, which puts the dispose inside the delivery every time.
  /// </summary>
  [Test]
  public async Task Dispose_WhileAnExceptionIsBeingDelivered_LogsNothingMoreAsync() {
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions {
      EnableFirstChanceExceptionLogging = true,
      FirstChanceExceptionTypeAllowList = [typeof(FirstChanceMarkerException).FullName!],
    });
    foreach (var raise in new Func<string>[] { _raiseUnobservedException, _throwAndCatchFirstChance }) {
      var firstLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
      var secondLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
      using var first = new UnobservedExceptionDiagnostics(firstLogger, options);
      using var second = new UnobservedExceptionDiagnostics(secondLogger, options);
      firstLogger.OnLog = second.Dispose;

      var marker = raise();

      await Assert.That(firstLogger.CountOf(marker)).IsEqualTo(1);
      await Assert.That(secondLogger.CountOf(marker)).IsEqualTo(0)
        .Because("the second host was disposed before the delivery reached it");
    }
  }

  /// <summary>
  /// The runtime calls every host's handler on the finalizer thread, one after the other: an exception out of one would
  /// stop the ones after it and end the process. A host whose logger throws therefore loses only its own entry.
  /// </summary>
  [Test]
  public async Task UnobservedTaskException_WhenOneHostsLoggerThrows_IsStillLoggedByTheOthersAsync() {
    var throwingLogger = new CapturingLogger<UnobservedExceptionDiagnostics> {
      OnLog = () => throw new InvalidOperationException("the log sink is gone"),
    };
    var secondLogger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions());
    using var first = new UnobservedExceptionDiagnostics(throwingLogger, options);
    using var second = new UnobservedExceptionDiagnostics(secondLogger, options);

    var marker = _raiseUnobservedException();

    await Assert.That(throwingLogger.CountOf(marker)).IsEqualTo(1).Because("positive control: the first host was asked, and threw");
    await Assert.That(secondLogger.CountOf(marker)).IsEqualTo(1);
  }

  /// <summary>
  /// A constructor with a null logger throws ArgumentNullException — locks the
  /// "fail fast on bad DI wiring" contract so a misconfigured host crashes at
  /// startup instead of silently swallowing future unobserved exceptions.
  /// </summary>
  [Test]
  public async Task Constructor_NullLogger_ThrowsArgumentNullExceptionAsync() {
    var caught = await Assert.That(() => {
      _ = new UnobservedExceptionDiagnostics(null!, Options.Create(new UnobservedExceptionDiagnosticsOptions()));
      return Task.CompletedTask;
    }).ThrowsExactly<ArgumentNullException>();
    await Assert.That(caught!.ParamName).IsEqualTo("logger");
  }

  /// <summary>
  /// A constructor with a null options instance throws ArgumentNullException —
  /// same fail-fast contract as the null-logger test.
  /// </summary>
  [Test]
  public async Task Constructor_NullOptions_ThrowsArgumentNullExceptionAsync() {
    var logger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var caught = await Assert.That(() => {
      _ = new UnobservedExceptionDiagnostics(logger, null!);
      return Task.CompletedTask;
    }).ThrowsExactly<ArgumentNullException>();
    await Assert.That(caught!.ParamName).IsEqualTo("options");
  }

  /// <summary>
  /// FirstChanceException allow-list filter: when configured with a specific
  /// type, only exceptions whose <c>FullName</c> matches are logged. The
  /// helper method exposed via the options instance is the filter; this test
  /// locks both the allow-match and the allow-miss paths.
  /// </summary>
  [Test]
  public async Task FirstChanceAllowList_NonMatchingType_IsExcludedAsync() {
    var options = new UnobservedExceptionDiagnosticsOptions {
      EnableFirstChanceExceptionLogging = true,
      FirstChanceExceptionTypeAllowList = ["System.InvalidOperationException"],
    };

    await Assert.That(options.IncludeExceptionTypeInFirstChanceLog("System.InvalidOperationException")).IsTrue()
      .Because("Allow-list match: type name appears in the configured list, so first-chance logging fires.");
    await Assert.That(options.IncludeExceptionTypeInFirstChanceLog("System.ArgumentNullException")).IsFalse()
      .Because("Allow-list miss: type not in the configured list, so first-chance logging stays silent. This is the operator-controlled diagnostic narrowing in v0.651.");
    await Assert.That(options.IncludeExceptionTypeInFirstChanceLog("")).IsFalse()
      .Because("Empty-string type name should not match a configured non-empty allow-list entry.");
  }

  /// <summary>
  /// Empty/null allow-list = "log all" semantics. v0.651 design choice: when
  /// the operator hasn't narrowed the filter, every first-chance exception
  /// (except OCE, filtered earlier) flows through to logging. This is the
  /// default diagnostic-deploy posture.
  /// </summary>
  [Test]
  public async Task FirstChanceAllowList_NullOrEmpty_MatchesAllTypesAsync() {
    var nullList = new UnobservedExceptionDiagnosticsOptions {
      EnableFirstChanceExceptionLogging = true,
      FirstChanceExceptionTypeAllowList = null,
    };
    var emptyList = new UnobservedExceptionDiagnosticsOptions {
      EnableFirstChanceExceptionLogging = true,
      FirstChanceExceptionTypeAllowList = [],
    };

    foreach (var options in new[] { nullList, emptyList }) {
      await Assert.That(options.IncludeExceptionTypeInFirstChanceLog("System.InvalidOperationException")).IsTrue()
        .Because("Null/empty allow-list = wide-open filter. Operator hasn't narrowed; every type passes.");
      await Assert.That(options.IncludeExceptionTypeInFirstChanceLog("Some.Other.ExceptionType")).IsTrue()
        .Because("Same as above — null/empty list means no filtering.");
    }
  }

  /// <summary>
  /// The end-to-end invariant: when a fire-and-forget <see cref="Task"/>
  /// throws and is allowed to be finalized, the
  /// <see cref="UnobservedExceptionDiagnostics"/> handler captures the
  /// exception and logs it at Error level. Without this hook, the runtime
  /// silently suppresses the exception on .NET 4.5+ and we lose all
  /// forensic signal — the exact gap that motivated v0.651.
  /// </summary>
  [Test]
  public async Task UnobservedTaskException_HandlerLogsAtErrorLevelAsync() {
    var logger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions());
    using var diagnostics = new UnobservedExceptionDiagnostics(logger, options);

    var marker = _raiseUnobservedException();

    var hit = logger.Snapshot().Single(e => e.Exception?.ToString().Contains(marker, StringComparison.Ordinal) == true);
    await Assert.That(hit.Level).IsEqualTo(LogLevel.Error)
      .Because("v0.651 design: unobserved exceptions are surface-level forensic signal, so Error level matches their operational severity and keeps them out of Information/Warning noise.");
  }

  /// <summary>
  /// The warm-up hosted service resolves the diagnostics dependency so the process-wide
  /// hooks are wired at startup. Its Start/Stop are trivial no-ops that must not throw.
  /// Covers the WarmUp ctor, StartAsync, and StopAsync.
  /// </summary>
  [Test]
  public async Task WarmUp_StartAndStop_CompleteWithoutThrowingAsync() {
    var logger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions());
    using var diagnostics = new UnobservedExceptionDiagnostics(logger, options);

    var warmUp = new UnobservedExceptionDiagnosticsWarmUp(diagnostics);
    await warmUp.StartAsync(CancellationToken.None);
    await warmUp.StopAsync(CancellationToken.None);

    // Both lifecycle methods returned completed tasks; reaching here is the success signal.
    await Assert.That(logger.Snapshot()).IsNotNull();
  }

  /// <summary>
  /// The warm-up service rejects a null dependency — fail-fast on bad DI wiring.
  /// </summary>
  [Test]
  public async Task WarmUp_NullDiagnostics_ThrowsArgumentNullExceptionAsync() {
    var caught = await Assert.That(() => {
      _ = new UnobservedExceptionDiagnosticsWarmUp(null!);
      return Task.CompletedTask;
    }).ThrowsExactly<ArgumentNullException>();
    await Assert.That(caught!.ParamName).IsEqualTo("diagnostics");
  }

  /// <summary>
  /// End-to-end first-chance path: with FirstChanceException logging enabled and an
  /// allow-list naming a marker exception type, throwing+catching an instance of that type
  /// drives the live <c>_onFirstChanceException</c> handler through its allow-match and
  /// Debug-enabled log. The handler subscription (constructor) and unsubscription (Dispose)
  /// are exercised by construction/disposal here. A Debug-enabled logger is required so the
  /// IsEnabled(Debug) gate opens.
  /// </summary>
  [Test]
  public async Task FirstChanceException_EnabledWithMatchingAllowList_LogsAtDebugAsync() {
    var logger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions {
      EnableFirstChanceExceptionLogging = true,
      FirstChanceExceptionTypeAllowList = [typeof(FirstChanceMarkerException).FullName!],
    });

    var marker = $"WhizbangFirstChanceTest-{Guid.NewGuid():N}";
    using (var diagnostics = new UnobservedExceptionDiagnostics(logger, options)) {
      // Throwing then catching the marker type triggers FirstChanceException synchronously
      // on this thread, driving the handler while the diagnostics owns the subscription.
      try {
        throw new FirstChanceMarkerException(marker);
      } catch (FirstChanceMarkerException) {
        // Expected — the first-chance handler already fired before we caught it.
      }
    }

    var hit = logger.Snapshot().FirstOrDefault(e =>
      e.Level == LogLevel.Debug && e.Exception?.Message.Contains(marker, StringComparison.Ordinal) == true);
    await Assert.That(hit is not null).IsTrue()
      .Because("an allow-listed first-chance exception must be logged at Debug carrying the original exception");
  }

  /// <summary>
  /// The first-chance handler filters out <see cref="OperationCanceledException"/> — these
  /// are high-volume and low-signal, so they must never be logged even when first-chance
  /// logging is enabled with a wide-open allow-list. Covers the OCE early-return arm.
  /// </summary>
  [Test]
  public async Task FirstChanceException_OperationCanceled_IsNotLoggedAsync() {
    var logger = new CapturingLogger<UnobservedExceptionDiagnostics>();
    var options = Options.Create(new UnobservedExceptionDiagnosticsOptions {
      EnableFirstChanceExceptionLogging = true,
      FirstChanceExceptionTypeAllowList = null, // wide open — only the OCE filter can exclude
    });

    var marker = $"WhizbangOceTest-{Guid.NewGuid():N}";
    using (var diagnostics = new UnobservedExceptionDiagnostics(logger, options)) {
      try {
        throw new OperationCanceledException(marker);
      } catch (OperationCanceledException) {
        // Expected — the handler saw it first and returned early.
      }
    }

    var oceHit = logger.Snapshot().FirstOrDefault(e => e.Exception?.Message.Contains(marker, StringComparison.Ordinal) == true);
    await Assert.That(oceHit is null).IsTrue()
      .Because("OperationCanceledException is filtered out of first-chance logging as low-signal noise");
  }

  public sealed class FirstChanceMarkerException : Exception {
    public FirstChanceMarkerException() { }
    public FirstChanceMarkerException(string message) : base(message) { }
    public FirstChanceMarkerException(string message, Exception innerException) : base(message, innerException) { }
  }

  /// <summary>
  /// Abandons a faulted task and has the runtime report it, returning the marker its exception carries. The task is made
  /// on a thread that has ended before the collection, so no stack can still hold it, and the runtime raises the event
  /// from the finalizer this waits for: when this returns, every handler has run.
  /// </summary>
  private static string _raiseUnobservedException() {
    var marker = $"WhizbangUnobservedTest-{Guid.NewGuid():N}";
    var abandoning = new Thread(() => _ = Task.FromException(new InvalidOperationException(marker)));
    abandoning.Start();
    abandoning.Join();
    ReleaseCheck.Collect();
    return marker;
  }

  /// <summary>Throws and catches a marker exception; first-chance handlers have run by the time the catch is entered.</summary>
  private static string _throwAndCatchFirstChance() {
    var marker = $"WhizbangFirstChanceTest-{Guid.NewGuid():N}";
    try {
      throw new FirstChanceMarkerException(marker);
    } catch (FirstChanceMarkerException) {
      return marker;
    }
  }
}
