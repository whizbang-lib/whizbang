// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2788: the cursor cache keeps whether a rebuild held each pair's cursor when it was read, clears it when a read says
/// it is not held, and forgets it with the rest of the pair's cached state.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
public class PerspectiveCursorCacheRebuildHoldTests {
  private const string PERSPECTIVE = "Test.Perspective";

  [Test]
  public async Task AHold_IsKeptPerPair_UntilAReadSaysItIsNotHeldAsync() {
    var cache = new PerspectiveCursorCache();
    var stream = Guid.CreateVersion7();

    cache.SetHeldByRebuild(stream, PERSPECTIVE, held: true);
    var held = (cache.IsHeldByRebuild(stream, PERSPECTIVE), cache.IsHeldByRebuild(stream, "Other.Perspective"));
    cache.SetHeldByRebuild(stream, PERSPECTIVE, held: false);

    await Assert.That(held).IsEqualTo((true, false));
    await Assert.That(cache.IsHeldByRebuild(stream, PERSPECTIVE)).IsFalse();
  }

  [Test]
  public async Task AHold_IsForgotten_ByInvalidate_InvalidateStream_Clear_AndEvictionAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var cache = new PerspectiveCursorCache(new PerspectiveStreamAffinityOptions { IdleEvictionWindow = TimeSpan.FromMinutes(15) }, clock);
    var (a, b, c, d) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { a, b, c, d }) {
      cache.SetHeldByRebuild(stream, PERSPECTIVE, held: true);
    }

    cache.Invalidate(a, PERSPECTIVE);
    cache.InvalidateStream(b);
    await Assert.That(cache.IsHeldByRebuild(a, PERSPECTIVE)).IsFalse();
    await Assert.That(cache.IsHeldByRebuild(b, PERSPECTIVE)).IsFalse();
    await Assert.That(cache.IsHeldByRebuild(c, PERSPECTIVE)).IsTrue();

    clock.Advance(TimeSpan.FromMinutes(16));
    cache.SetHeldByRebuild(d, PERSPECTIVE, held: true);
    _ = cache.RunSweepNowForTests();
    await Assert.That(cache.IsHeldByRebuild(c, PERSPECTIVE)).IsFalse().Because("an idle stream is evicted whole");
    await Assert.That(cache.IsHeldByRebuild(d, PERSPECTIVE)).IsTrue().Because("setting it touched the stream");

    cache.Clear();
    await Assert.That(cache.IsHeldByRebuild(d, PERSPECTIVE)).IsFalse();
  }
}
