// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;
using TUnit.Core.Enums;
using TUnit.Core.Interfaces;

[assembly: Whizbang.Tests.Shared.ReportStalledTests]

namespace Whizbang.Tests.Shared;

// Compiled into every test project, whose own usings can bring a type of the same name into scope (HotChocolate has a
// Path), so the framework types that collide are written in full.

/// <summary>
/// Has a test module that stops making progress name the tests it is still running, itself. Compiled into every test
/// executable under tests/ (tests/Directory.Build.props).
/// </summary>
/// <remarks>
/// <para>
/// The testing platform's hang dump ends a module after a time with no test activity and prints the tests still
/// running, but only after it has named the dump file, and naming it can throw (#2733: a BadImageFormatException
/// reading the entry assembly's attributes, with coverage, the TRX report and the crash dump on together). The module
/// then aborts with no list, no dump and no TRX, and the hung test cannot be named. This report does not depend on the
/// platform: after <see cref="AFTER_VARIABLE"/> with no test starting or finishing, the module writes the tests still
/// running, longest first, to <c>&lt;module&gt;_&lt;pid&gt;_stalled.log</c> in <see cref="DIRECTORY_VARIABLE"/>.
/// </para>
/// <para>
/// scripts/Run-Tests.ps1 sets both whenever it asks for a hang dump, with half the dump's timeout, so the report is
/// written while the hung test still runs; the CI suites upload it with the hang dumps. Unset, nothing is tracked.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class ReportStalledTestsAttribute : Attribute, ITestStartEventReceiver, ITestEndEventReceiver {
  /// <summary>How long no test may start or finish before the module reports a stall, as 45s, 5m or 1h.</summary>
  internal const string AFTER_VARIABLE = "WHIZBANG_STALLED_TEST_REPORT_AFTER";

  /// <summary>The directory the report is written to.</summary>
  internal const string DIRECTORY_VARIABLE = "WHIZBANG_STALLED_TEST_REPORT_DIRECTORY";

  private static readonly Lazy<StalledTestMonitor?> _fromEnvironment = new(() => FromEnvironment(Environment.GetEnvironmentVariable, TimeProvider.System)); // review-checks:allow the stall report watches real elapsed time in a live run; tests inject a FakeTimeProvider

  private readonly Func<StalledTestMonitor?> _monitor;

  /// <summary>The receiver every test module carries: on when the run set <see cref="AFTER_VARIABLE"/>.</summary>
  public ReportStalledTestsAttribute() : this(() => _fromEnvironment.Value) {
  }

  /// <summary>A receiver reporting to <paramref name="monitor"/>; null for none.</summary>
  internal ReportStalledTestsAttribute(Func<StalledTestMonitor?> monitor) => _monitor = monitor;

  /// <summary>The monitor the run's settings ask for, read through <paramref name="variable"/>, for this process.</summary>
  internal static StalledTestMonitor? FromEnvironment(Func<string, string?> variable, TimeProvider clock) =>
    FromSettings(variable(AFTER_VARIABLE), variable(DIRECTORY_VARIABLE), AppDomain.CurrentDomain.FriendlyName, Environment.ProcessId, clock);

  /// <summary>
  /// The monitor the settings ask for: none without a quiet period, else one writing to <paramref name="directory"/>.
  /// </summary>
  internal static StalledTestMonitor? FromSettings(string? after, string? directory, string moduleName, int processId, TimeProvider clock) {
    var quietPeriod = StalledTestMonitor.ParseQuietPeriod(after);
    return quietPeriod is null
      ? null
      : new StalledTestMonitor(quietPeriod.Value, clock, StalledTestMonitor.FileSink(directory, moduleName, processId));
  }

  /// <summary>First, so a test's start is seen before any other receiver can stall it.</summary>
  public int Order => int.MinValue;

  // Before the test's own [Before(Test)] hooks start and after its [After(Test)] hooks end: a hook that hangs is the
  // test's hang.
  EventReceiverStage ITestStartEventReceiver.Stage => EventReceiverStage.Early;

  EventReceiverStage ITestEndEventReceiver.Stage => EventReceiverStage.Late;

  /// <inheritdoc />
  public ValueTask OnTestStart(TestContext context) {
    _monitor()?.Started(context, $"{context.Metadata.TestDetails.ClassType.FullName}.{context.Metadata.DisplayName}");
    return default;
  }

  /// <inheritdoc />
  public ValueTask OnTestEnd(TestContext context) {
    _monitor()?.Ended(context);
    return default;
  }
}

/// <summary>
/// Tracks the tests a module is running and reports them once no test has started or finished for a quiet period.
/// One report per stall: any test starting or finishing ends the stall and starts the quiet period again.
/// </summary>
internal sealed partial class StalledTestMonitor : IDisposable {
  private readonly global::System.Threading.Lock _lock = new();
  private readonly Dictionary<object, (string Name, long StartedAt)> _running = new(ReferenceEqualityComparer.Instance);
  private readonly TimeSpan _quietPeriod;
  private readonly TimeProvider _clock;
  private readonly Action<string> _report;
  private readonly ITimer _timer;

  /// <summary>A monitor that reports to <paramref name="report"/>; it reports nothing until a test starts.</summary>
  /// <param name="quietPeriod">How long no test may start or finish before the running tests are reported.</param>
  /// <param name="clock">The clock the quiet period is measured on.</param>
  /// <param name="report">Receives each report.</param>
  public StalledTestMonitor(TimeSpan quietPeriod, TimeProvider clock, Action<string> report) {
    _quietPeriod = quietPeriod;
    _clock = clock;
    _report = report;
    _timer = clock.CreateTimer(_ => _onQuiet(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
  }

  /// <summary>A test started; <paramref name="test"/> is the identity its end is reported with.</summary>
  public void Started(object test, string name) {
    lock (_lock) {
      _running[test] = (name, _clock.GetTimestamp());
      _timer.Change(_quietPeriod, Timeout.InfiniteTimeSpan);
    }
  }

  /// <summary>A test finished, whatever its outcome.</summary>
  public void Ended(object test) {
    lock (_lock) {
      _running.Remove(test);
      _timer.Change(_quietPeriod, Timeout.InfiniteTimeSpan);
    }
  }

  private void _onQuiet() {
    string report;
    lock (_lock) {
      if (_running.Count == 0) {
        return;
      }
      var running = _running.Values
        .Select(test => (test.Name, Elapsed: _clock.GetElapsedTime(test.StartedAt)))
        .OrderByDescending(test => test.Elapsed)
        .ThenBy(test => test.Name, StringComparer.Ordinal);
      var text = new StringBuilder();
      text.Append(CultureInfo.InvariantCulture, $"No test in this module has started or finished for {_quietPeriod:hh\\:mm\\:ss}. {_running.Count} test(s) still running, longest first:");
      foreach (var (name, elapsed) in running) {
        text.Append(CultureInfo.InvariantCulture, $"\n  [{elapsed:hh\\:mm\\:ss}] {name}");
      }
      report = text.ToString();
    }
    _report(report);
  }

  /// <summary>
  /// Reads a quiet period written as the testing platform's hang dump timeout is: a whole number of seconds, minutes
  /// or hours (45s, 5m, 1h). Null or empty turns the report off; anything else is refused, so a misread setting never
  /// silently turns it off.
  /// </summary>
  public static TimeSpan? ParseQuietPeriod(string? value) {
    if (string.IsNullOrEmpty(value)) {
      return null;
    }
    var match = _quietPeriodPattern().Match(value);
    if (!match.Success) {
      throw new ArgumentException($"{ReportStalledTestsAttribute.AFTER_VARIABLE} '{value}' is not a whole number of seconds, minutes or hours, such as 5m.", nameof(value));
    }
    var amount = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    return match.Groups[2].Value switch {
      "s" => TimeSpan.FromSeconds(amount),
      "m" => TimeSpan.FromMinutes(amount),
      _ => TimeSpan.FromHours(amount),
    };
  }

  /// <summary>
  /// Writes each report to standard error and appends it to <c>&lt;moduleName&gt;_&lt;processId&gt;_stalled.log</c> in
  /// <paramref name="directory"/>, creating it; with no directory, to standard error only.
  /// </summary>
  public static Action<string> FileSink(string? directory, string moduleName, int processId) => report => {
    global::System.Console.Error.WriteLine(report);
    if (string.IsNullOrEmpty(directory)) {
      return;
    }
    global::System.IO.Directory.CreateDirectory(directory);
    global::System.IO.File.AppendAllText(global::System.IO.Path.Combine(directory, $"{moduleName}_{processId}_stalled.log"), report + "\n");
  };

  /// <summary>Stops the monitor; no report is made after it.</summary>
  public void Dispose() => _timer.Dispose();

  [GeneratedRegex("^([1-9][0-9]*)([smh])$")]
  private static partial Regex _quietPeriodPattern();
}
