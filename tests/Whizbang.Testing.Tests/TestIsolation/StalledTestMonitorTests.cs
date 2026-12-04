// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;
using TUnit.Core.Interfaces;
using Whizbang.Tests.Shared;

namespace Whizbang.Testing.Tests.TestIsolation;

/// <summary>
/// A test module that stops making progress names the tests still running itself (tests/StalledTestReport.cs,
/// compiled into every test executable by tests/Directory.Build.props), so a hang is diagnosable even when the testing
/// platform's hang dump fails before it prints its own list (#2733).
/// </summary>
/// <remarks>
/// The monitor runs on the clock it is given; every test here drives a <see cref="FakeTimeProvider"/>, so each
/// quiet period is exact and nothing waits on real time.
/// </remarks>
public class StalledTestMonitorTests {
  private static readonly TimeSpan _quiet = TimeSpan.FromMinutes(5);

  private sealed class Harness : IDisposable {
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
    public List<string> Reports { get; } = [];
    public StalledTestMonitor Monitor { get; }

    public Harness() => Monitor = new StalledTestMonitor(_quiet, Clock, Reports.Add);

    public void Dispose() => Monitor.Dispose();
  }

  [Test]
  public async Task NothingStartsOrEndsForTheQuietPeriod_ReportsEveryRunningTestLongestFirstAsync() {
    using var h = new Harness();
    var a = new object();
    var b = new object();

    h.Monitor.Started(a, "Ns.ClassA.HangsAsync");
    h.Clock.Advance(TimeSpan.FromMinutes(2));
    h.Monitor.Started(b, "Ns.ClassB.AlsoHangsAsync");
    h.Clock.Advance(_quiet - TimeSpan.FromSeconds(1));
    await Assert.That(h.Reports).IsEmpty().Because("the quiet period has not passed since the last test started");

    h.Clock.Advance(TimeSpan.FromSeconds(1));

    await Assert.That(h.Reports).Count().IsEqualTo(1);
    var lines = h.Reports[0].Split('\n');
    await Assert.That(lines[0]).IsEqualTo("No test in this module has started or finished for 00:05:00. 2 test(s) still running, longest first:");
    await Assert.That(lines[1]).IsEqualTo("  [00:07:00] Ns.ClassA.HangsAsync");
    await Assert.That(lines[2]).IsEqualTo("  [00:05:00] Ns.ClassB.AlsoHangsAsync");
  }

  [Test]
  public async Task TestsKeepFinishing_NeverReportsAsync() {
    using var h = new Harness();
    var stuck = new object();
    h.Monitor.Started(stuck, "Ns.Class.LongButMovingAsync");

    for (var i = 0; i < 5; i++) {
      h.Clock.Advance(_quiet - TimeSpan.FromSeconds(1));
      var other = new object();
      h.Monitor.Started(other, $"Ns.Class.Quick{i}Async");
      h.Monitor.Ended(other);
    }

    await Assert.That(h.Reports).IsEmpty().Because("every quiet period was cut short by a test finishing");
  }

  [Test]
  public async Task NothingRunning_NeverReportsAsync() {
    using var h = new Harness();
    var test = new object();
    h.Monitor.Started(test, "Ns.Class.DoneAsync");
    h.Monitor.Ended(test);

    h.Clock.Advance(_quiet * 3);

    await Assert.That(h.Reports).IsEmpty().Because("an idle module between tests is not a stalled one");
  }

  [Test]
  public async Task OneStall_ReportsOnceUntilTestsMoveAgainAsync() {
    using var h = new Harness();
    var first = new object();
    h.Monitor.Started(first, "Ns.Class.FirstAsync");
    h.Clock.Advance(_quiet * 3);
    await Assert.That(h.Reports).Count().IsEqualTo(1).Because("one stall is reported once");

    h.Monitor.Ended(first);
    h.Monitor.Started(new object(), "Ns.Class.SecondAsync");
    h.Clock.Advance(_quiet);

    await Assert.That(h.Reports).Count().IsEqualTo(2).Because("a new stall after the tests moved again is reported again");
    await Assert.That(h.Reports[1]).Contains("Ns.Class.SecondAsync");
    await Assert.That(h.Reports[1]).DoesNotContain("Ns.Class.FirstAsync");
  }

  [Test]
  public async Task TestsThatStartedTogether_AreListedByNameAsync() {
    using var h = new Harness();
    h.Monitor.Started(new object(), "Ns.Class.ZetaAsync");
    h.Monitor.Started(new object(), "Ns.Class.AlphaAsync");
    h.Clock.Advance(_quiet);

    var lines = h.Reports.Single().Split('\n');
    await Assert.That(lines[1]).IsEqualTo("  [00:05:00] Ns.Class.AlphaAsync");
    await Assert.That(lines[2]).IsEqualTo("  [00:05:00] Ns.Class.ZetaAsync");
  }

  [Test]
  public async Task EndOfATestItNeverSawStart_IsIgnoredAsync() {
    using var h = new Harness();
    h.Monitor.Started(new object(), "Ns.Class.RunningAsync");

    h.Monitor.Ended(new object());
    h.Clock.Advance(_quiet);

    await Assert.That(h.Reports.Single()).Contains("1 test(s) still running");
  }

  [Test]
  public async Task Disposed_NeverReportsAsync() {
    var h = new Harness();
    h.Monitor.Started(new object(), "Ns.Class.RunningAsync");

    h.Dispose();
    h.Clock.Advance(_quiet * 2);

    await Assert.That(h.Reports).IsEmpty();
  }

  [Test]
  [Arguments("45s", 45)]
  [Arguments("5m", 300)]
  [Arguments("1h", 3600)]
  public async Task ParseQuietPeriod_ReadsSecondsMinutesAndHoursAsync(string value, int seconds) {
    await Assert.That(StalledTestMonitor.ParseQuietPeriod(value)).IsEqualTo(TimeSpan.FromSeconds(seconds));
  }

  [Test]
  [Arguments(null)]
  [Arguments("")]
  public async Task ParseQuietPeriod_NothingSet_TurnsTheReportOffAsync(string? value) {
    await Assert.That(StalledTestMonitor.ParseQuietPeriod(value)).IsNull();
  }

  [Test]
  [Arguments("7")]
  [Arguments("0m")]
  [Arguments("5min")]
  [Arguments("-5m")]
  public async Task ParseQuietPeriod_AValueItCannotRead_IsRefusedLoudlyAsync(string value) {
    await Assert.That(() => StalledTestMonitor.ParseQuietPeriod(value))
      .Throws<ArgumentException>()
      .Because("a misread setting would silently turn the report off");
  }

  [Test]
  public async Task Receiver_ReportsTheRunningTestByClassAndDisplayNameAsync() {
    using var h = new Harness();
    var receiver = new ReportStalledTestsAttribute(() => h.Monitor);
    var context = TestContext.Current!;

    await receiver.OnTestStart(context);
    h.Clock.Advance(_quiet);

    await Assert.That(h.Reports.Single())
      .Contains($"  [00:05:00] {typeof(StalledTestMonitorTests).FullName}.{nameof(Receiver_ReportsTheRunningTestByClassAndDisplayNameAsync)}");
  }

  [Test]
  public async Task Receiver_ATestThatEnded_IsNoLongerRunningAsync() {
    using var h = new Harness();
    var receiver = new ReportStalledTestsAttribute(() => h.Monitor);
    var context = TestContext.Current!;

    await receiver.OnTestStart(context);
    await receiver.OnTestEnd(context);
    h.Clock.Advance(_quiet * 2);

    await Assert.That(h.Reports).IsEmpty();
  }

  [Test]
  public async Task Receiver_ReportOff_TracksNothingAsync() {
    var receiver = new ReportStalledTestsAttribute(() => null);
    var context = TestContext.Current!;

    await Assert.That(async () => {
      await receiver.OnTestStart(context);
      await receiver.OnTestEnd(context);
    }).ThrowsNothing();
  }

  [Test]
  public async Task Receiver_StartsBeforeTheTestsHooksAndEndsAfterThemAsync() {
    var receiver = new ReportStalledTestsAttribute(() => null);

    await Assert.That(((ITestStartEventReceiver)receiver).Stage).IsEqualTo(EventReceiverStage.Early);
    await Assert.That(((ITestEndEventReceiver)receiver).Stage).IsEqualTo(EventReceiverStage.Late);
    await Assert.That(receiver.Order).IsEqualTo(int.MinValue);
  }

  [Test]
  public async Task FromSettings_NoQuietPeriod_TurnsTheReportOffAsync() {
    await Assert.That(ReportStalledTestsAttribute.FromSettings(null, "/results", "Module.Tests", 1, new FakeTimeProvider())).IsNull();
  }

  [Test]
  public async Task FromSettings_AQuietPeriod_TurnsTheReportOnAsync() {
    using var monitor = ReportStalledTestsAttribute.FromSettings("5m", null, "Module.Tests", 1, new FakeTimeProvider());

    await Assert.That(monitor).IsNotNull();
  }

  [Test]
  public async Task FromEnvironment_ReadsTheQuietPeriodAndDirectoryTheRunSetAsync() {
    var read = new List<string>();
    using var monitor = ReportStalledTestsAttribute.FromEnvironment(name => {
      read.Add(name);
      return name == ReportStalledTestsAttribute.AFTER_VARIABLE ? "5m" : null;
    }, new FakeTimeProvider());

    await Assert.That(monitor).IsNotNull();
    await Assert.That(read).IsEquivalentTo([ReportStalledTestsAttribute.AFTER_VARIABLE, ReportStalledTestsAttribute.DIRECTORY_VARIABLE]);
  }

  [Test]
  public async Task FromEnvironment_NothingSet_TurnsTheReportOffAsync() {
    await Assert.That(ReportStalledTestsAttribute.FromEnvironment(_ => null, new FakeTimeProvider())).IsNull();
  }

  [Test]
  public async Task TheReceiverEveryModuleCarries_TakesItsMonitorFromTheRunsSettingsAsync() {
    // The parameterless receiver is the one the assembly attribute creates; its monitor is the process's, from the
    // run's settings, so this only checks that it reaches it without failing the test it observes.
    var receiver = new ReportStalledTestsAttribute();
    var context = TestContext.Current!;

    await Assert.That(async () => {
      await receiver.OnTestStart(context);
      await receiver.OnTestEnd(context);
    }).ThrowsNothing();
  }
}
