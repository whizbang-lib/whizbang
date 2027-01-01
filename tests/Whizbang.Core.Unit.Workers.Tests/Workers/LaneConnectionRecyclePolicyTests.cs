// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// When a lane slot closes its connection: after heavy work, and at its lifetime cap; a light loop's cycle alone never
/// recycles a young connection.
/// </summary>
[Category("Workers")]
public class LaneConnectionRecyclePolicyTests {
  private static readonly TimeSpan _young = TimeSpan.FromSeconds(30);

  [Test]
  public async Task AHeavyCycle_RecyclesEvenAYoungConnectionAsync() {
    var policy = new LaneConnectionRecyclePolicy(LaneConnectionRecycleSettings.Default);

    await Assert.That(policy.ShouldRecycle(_young, heavyCycleEnded: true)).IsTrue()
      .Because("the backend that ran the heavy cycle holds what it cached until it exits, and DISCARD frees none of it");
  }

  [Test]
  public async Task ALightCycle_KeepsAYoungConnectionAsync() {
    var policy = new LaneConnectionRecyclePolicy(LaneConnectionRecycleSettings.Default);

    await Assert.That(policy.ShouldRecycle(_young, heavyCycleEnded: false)).IsFalse()
      .Because("a light loop runs every minute; recycling it per cycle would reconnect every minute");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AConnectionAtItsLifetimeCap_IsRecycledWhateverTheCycleAsync(bool heavy) {
    var policy = new LaneConnectionRecyclePolicy(new LaneConnectionRecycleSettings(false, TimeSpan.FromMinutes(10)));

    await Assert.That(policy.ShouldRecycle(TimeSpan.FromMinutes(10), heavy)).IsTrue();
    await Assert.That(policy.ShouldRecycle(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1), heavy)).IsFalse()
      .Because("with recycling after heavy cycles off, only the cap closes the connection");
  }

  [Test]
  public async Task NoCap_NeverRecyclesByAgeAsync() {
    var policy = new LaneConnectionRecyclePolicy(new LaneConnectionRecycleSettings(false, TimeSpan.Zero));

    await Assert.That(policy.ShouldRecycle(TimeSpan.FromDays(30), heavyCycleEnded: true)).IsFalse();
  }

  [Test]
  public async Task TheDefaults_RecycleAfterHeavyWork_AndCapAtTenMinutesAsync() {
    var settings = LaneConnectionRecycleSettings.Default;

    await Assert.That(settings.RecycleAfterHeavyCycle).IsTrue();
    await Assert.That(settings.MaxLifetime).IsEqualTo(TimeSpan.FromSeconds(600));
    await Assert.That(new LaneConnectionRecyclePolicy(settings).Settings).IsSameReferenceAs(settings);
  }

  [Test]
  public async Task From_ReadsTheConfigurationValues_ZeroMeaningNoCapAsync() {
    await Assert.That(LaneConnectionRecycleSettings.From(false, 0)).IsEqualTo(new LaneConnectionRecycleSettings(false, TimeSpan.Zero));
    await Assert.That(LaneConnectionRecycleSettings.From(true, 90)).IsEqualTo(new LaneConnectionRecycleSettings(true, TimeSpan.FromSeconds(90)));
    await Assert.That(() => LaneConnectionRecycleSettings.From(true, -1)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Validate_NamesANegativeLifetimeByItsKey_AndAcceptsZeroAndAboveAsync() {
    var failures = LaneConnectionRecycleSettings.Validate(-5, "Whizbang:Workers:MaintenanceLane");

    await Assert.That(failures).Count().IsEqualTo(1);
    await Assert.That(failures[0]).Contains("Whizbang:Workers:MaintenanceLane:MaxLifetimeSeconds");
    await Assert.That(LaneConnectionRecycleSettings.Validate(0, "s")).IsEmpty();
    await Assert.That(LaneConnectionRecycleSettings.Validate(600, "s")).IsEmpty();
  }

  [Test]
  public async Task ThePolicy_RefusesNoSettingsAsync() {
    await Assert.That(() => new LaneConnectionRecyclePolicy(null!)).Throws<ArgumentNullException>();
  }
}
