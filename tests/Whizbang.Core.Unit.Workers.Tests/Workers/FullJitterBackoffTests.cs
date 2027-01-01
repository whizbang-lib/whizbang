// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The backoff every connection retry shares (#2915): the bound doubles per failure up to a ceiling, each wait is drawn
/// at random under the bound so a fleet does not retry in step, and a refused connection asks for a floor that is still
/// spread rather than fixed. The draw is injected, so each wait is asserted exactly.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/FullJitterBackoff.cs</code-under-test>
[Category("Core")]
[Category("Workers")]
public class FullJitterBackoffTests {
  [Test]
  public async Task Next_DrawsUnderABoundThatDoublesToTheCeilingAsync() {
    var backoff = new FullJitterBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), () => 0.5);

    var waits = new List<TimeSpan>();
    for (var i = 0; i < 5; i++) {
      waits.Add(backoff.Next());
    }

    await Assert.That(waits).IsEquivalentTo([
      TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
      TimeSpan.FromMilliseconds(2500), TimeSpan.FromMilliseconds(2500),
    ]).Because("each wait is the draw's share of a bound that doubles from 1 s and stops at the 5 s ceiling");
    await Assert.That(backoff.Attempts).IsEqualTo(5);
  }

  [Test]
  public async Task Next_FullJitter_SpansZeroToTheBoundAsync() {
    var low = new FullJitterBackoff(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4), () => 0d);
    var high = new FullJitterBackoff(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4), () => 0.999);

    await Assert.That(low.Next()).IsEqualTo(TimeSpan.Zero)
      .Because("full jitter draws from the whole window, so an instance may retry at once");
    await Assert.That(high.Next()).IsLessThan(TimeSpan.FromSeconds(4));
  }

  [Test]
  public async Task Next_ADrawOutsideTheUnitRange_IsClampedAsync() {
    var below = new FullJitterBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), () => -3d);
    var above = new FullJitterBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), () => 7d);

    await Assert.That(below.Next()).IsEqualTo(TimeSpan.Zero);
    await Assert.That(above.Next()).IsEqualTo(TimeSpan.FromSeconds(2));
  }

  [Test]
  public async Task Next_AFloorBelowTheBound_DrawsBetweenTheFloorAndTheBoundAsync() {
    var backoff = new FullJitterBackoff(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), () => 0.5);

    var wait = backoff.Next(TimeSpan.FromSeconds(10));

    await Assert.That(wait).IsEqualTo(TimeSpan.FromSeconds(20))
      .Because("the floor is the shortest wait; the draw spreads the rest of the window");
  }

  [Test]
  public async Task Next_AFloorAboveTheBound_IsStillSpreadUpToTwiceTheFloorAsync() {
    var atZero = new FullJitterBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), () => 0d);
    var atHalf = new FullJitterBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), () => 0.5);

    await Assert.That(atZero.Next(TimeSpan.FromSeconds(5))).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(atHalf.Next(TimeSpan.FromSeconds(5))).IsEqualTo(TimeSpan.FromMilliseconds(7500))
      .Because("a refused fleet held to one fixed floor would come back in step; the floor's window is [floor, 2 x floor)");
  }

  [Test]
  public async Task Reset_StartsTheNextRunAtTheInitialBoundAsync() {
    var backoff = new FullJitterBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), () => 1d);
    _ = backoff.Next();
    _ = backoff.Next();
    _ = backoff.Next();
    await Assert.That(backoff.Bound).IsEqualTo(TimeSpan.FromSeconds(8));

    backoff.Reset();

    await Assert.That(backoff.Attempts).IsEqualTo(0);
    await Assert.That(backoff.Bound).IsEqualTo(TimeSpan.FromSeconds(1));
  }

  [Test]
  public async Task Bound_AVeryLongRun_StaysAtTheCeilingWithoutOverflowingAsync() {
    var backoff = new FullJitterBackoff(TimeSpan.FromMilliseconds(1), TimeSpan.FromHours(1), () => 1d);
    for (var i = 0; i < 200; i++) {
      _ = backoff.Next();
    }

    await Assert.That(backoff.Bound).IsEqualTo(TimeSpan.FromHours(1));
  }

  [Test]
  public async Task DefaultDraw_StaysWithinTheBoundAsync() {
    var backoff = new FullJitterBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

    var wait = backoff.Next();

    await Assert.That(wait).IsGreaterThanOrEqualTo(TimeSpan.Zero);
    await Assert.That(wait).IsLessThanOrEqualTo(TimeSpan.FromSeconds(1));
    await Assert.That(backoff.Initial).IsEqualTo(TimeSpan.FromSeconds(1));
    await Assert.That(backoff.Ceiling).IsEqualTo(TimeSpan.FromSeconds(1));
  }

  [Test]
  public async Task Construction_RefusesBoundsNoBackoffCouldUseAsync() {
    await Assert.That(() => new FullJitterBackoff(TimeSpan.Zero, TimeSpan.FromSeconds(1)))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => new FullJitterBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Draw_IsTheShareOfTheWindowAndNeverBelowTheFloorAsync() {
    await Assert.That(FullJitterBackoff.Draw(TimeSpan.FromSeconds(8), TimeSpan.Zero, 0.25)).IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(FullJitterBackoff.Draw(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(-1), 1d)).IsEqualTo(TimeSpan.FromSeconds(8));
    await Assert.That(FullJitterBackoff.Draw(TimeSpan.Zero, TimeSpan.FromSeconds(5), 0d)).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(FullJitterBackoff.Draw(TimeSpan.FromSeconds(-3), TimeSpan.Zero, 0.5)).IsEqualTo(TimeSpan.Zero)
      .Because("a bound below the floor never yields a wait below it");
  }

  [Test]
  public async Task RandomDraw_IsInTheUnitRangeAsync() {
    var draw = FullJitterBackoff.RandomDraw();

    await Assert.That(draw).IsGreaterThanOrEqualTo(0d);
    await Assert.That(draw).IsLessThan(1d);
  }
}
