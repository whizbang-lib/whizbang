// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2788: the cursor cache keeps the generation each pair's cursor had when it was read, and forgets it with the rest of
/// the pair's cached state, so a pair read again starts from what the store holds.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
public class PerspectiveCursorCacheGenerationTests {
  private const string PERSPECTIVE = "Test.Perspective";

  [Test]
  public async Task GenerationOf_IsWhatWasSet_PerPair_AndZeroForAPairNeverReadAsync() {
    var cache = new PerspectiveCursorCache();
    var stream = Guid.CreateVersion7();

    cache.SetGeneration(stream, PERSPECTIVE, 4);

    await Assert.That(cache.GenerationOf(stream, PERSPECTIVE)).IsEqualTo(4L);
    await Assert.That(cache.GenerationOf(stream, "Other.Perspective")).IsEqualTo(0L);
    await Assert.That(cache.GenerationOf(Guid.CreateVersion7(), PERSPECTIVE)).IsEqualTo(0L);
  }

  [Test]
  public async Task TheGeneration_IsForgotten_ByInvalidate_InvalidateStream_Clear_AndEvictionAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var cache = new PerspectiveCursorCache(new PerspectiveStreamAffinityOptions { IdleEvictionWindow = TimeSpan.FromMinutes(15) }, clock);
    var (a, b, c, d) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { a, b, c, d }) {
      cache.Set(stream, PERSPECTIVE, Guid.CreateVersion7());
      cache.SetGeneration(stream, PERSPECTIVE, 7);
    }

    cache.Invalidate(a, PERSPECTIVE);
    cache.InvalidateStream(b);
    await Assert.That(cache.GenerationOf(a, PERSPECTIVE)).IsEqualTo(0L);
    await Assert.That(cache.GenerationOf(b, PERSPECTIVE)).IsEqualTo(0L);
    await Assert.That(cache.GenerationOf(c, PERSPECTIVE)).IsEqualTo(7L);

    clock.Advance(TimeSpan.FromMinutes(16));
    cache.SetGeneration(d, PERSPECTIVE, 8);
    _ = cache.RunSweepNowForTests();
    await Assert.That(cache.GenerationOf(c, PERSPECTIVE)).IsEqualTo(0L).Because("an idle stream is evicted whole");
    await Assert.That(cache.GenerationOf(d, PERSPECTIVE)).IsEqualTo(8L).Because("setting it touched the stream");

    cache.Clear();
    await Assert.That(cache.GenerationOf(d, PERSPECTIVE)).IsEqualTo(0L);
  }
}
