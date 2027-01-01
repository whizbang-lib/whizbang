// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Tests.Shared;

namespace Whizbang.Testing.Tests.TestIsolation;

/// <summary>
/// Every test that sets no <c>[Timeout]</c> runs under a default one (tests/DefaultTestTimeout.cs, compiled into every
/// test project by Directory.Build.props), so a test that waits forever fails by name instead of holding its module
/// until the hang dump ends it (#2733).
/// </summary>
public class DefaultTestTimeoutTests {
  [Test]
  public async Task ATestWithNoTimeoutOfItsOwn_RunsUnderTheDefaultAsync() {
    var expected = DefaultTestTimeout.Resolve(Environment.GetEnvironmentVariable(DefaultTestTimeout.VARIABLE));

    await Assert.That(expected.HasValue).IsTrue().Because($"{DefaultTestTimeout.VARIABLE}=off turns the default off; unset it to run this test");
    await Assert.That(TestContext.Current!.Metadata.TestDetails.Timeout).IsEqualTo(expected)
      .Because("the module sets the default before any test is discovered, and TUnit applies it to a test without a [Timeout]");
  }

  [Test]
  [Timeout(123_000)]
  public async Task ATestWithATimeoutOfItsOwn_KeepsItAsync(CancellationToken cancellationToken) {
    await Assert.That(TestContext.Current!.Metadata.TestDetails.Timeout).IsEqualTo(TimeSpan.FromSeconds(123))
      .Because("an explicit [Timeout] wins over the default");
  }

  [Test]
  public async Task TheDefault_IsFiveMinutesAsync() {
    // Measured, not guessed: the slowest test CI runs without a [Timeout] of its own took at most 52 s across eight
    // merge queue runs, and the shortest hang dump a suite takes is 10 minutes (docs/TEST-PROJECTS.md, "Default test
    // timeout").
    await Assert.That(DefaultTestTimeout.Default).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  [Test]
  [Arguments(null)]
  [Arguments("")]
  public async Task Resolve_NothingSet_IsTheDefaultAsync(string? setting) {
    await Assert.That(DefaultTestTimeout.Resolve(setting)).IsEqualTo(DefaultTestTimeout.Default);
  }

  [Test]
  [Arguments("45s", 45)]
  [Arguments("10m", 600)]
  [Arguments("1h", 3600)]
  public async Task Resolve_ReadsSecondsMinutesAndHoursAsync(string setting, int seconds) {
    await Assert.That(DefaultTestTimeout.Resolve(setting)).IsEqualTo(TimeSpan.FromSeconds(seconds));
  }

  [Test]
  [Arguments("off")]
  [Arguments("OFF")]
  public async Task Resolve_Off_IsNoTimeout_ForADebuggingSessionAsync(string setting) {
    await Assert.That(DefaultTestTimeout.Resolve(setting)).IsNull();
  }

  [Test]
  [Arguments("7")]
  [Arguments("0m")]
  [Arguments("5min")]
  [Arguments("-5m")]
  [Arguments("none")]
  public async Task Resolve_AValueItCannotRead_IsRefusedLoudlyAsync(string setting) {
    await Assert.That(() => DefaultTestTimeout.Resolve(setting))
      .Throws<ArgumentException>().WithMessageContaining(DefaultTestTimeout.VARIABLE)
      .Because("a misread setting would silently change how long every test may run");
  }

  [Test]
  public async Task Apply_ATimeout_SetsTheDefaultAsync() {
    var set = new List<TimeSpan>();

    DefaultTestTimeout.Apply("45s", set.Add);

    await Assert.That(set).IsEquivalentTo([TimeSpan.FromSeconds(45)]);
  }

  [Test]
  public async Task Apply_Off_LeavesTheRunWithNoDefaultAsync() {
    var set = new List<TimeSpan>();

    DefaultTestTimeout.Apply("off", set.Add);

    await Assert.That(set).IsEmpty();
  }
}
