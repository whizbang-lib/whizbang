// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Async;

namespace Whizbang.Core.Tests.Async;

/// <summary>
/// A wake set reads its sources from callbacks on other threads (a source completing, the stop) while its owner may add a
/// source between waits. A read and an add that overlapped threw "Collection was modified" from the stop's callback. The
/// reader below adds a source while the set is reading its sources, which makes that overlap deterministic.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Async/WakeSet.cs</code-under-test>
public class WakeSetSourceListTests {
  [Test]
  public async Task ASourceAddedWhileTheSetReadsItsSources_DoesNotBreakTheReadAsync() {
    using var set = new WakeSet(new FakeTimeProvider(), CancellationToken.None);
    var added = Channel.CreateUnbounded<int>();
    var hooked = new AddsASourceOnItsFirstWait(() => set.Add(added.Reader));
    _ = set.Add(hooked);
    var ready = Channel.CreateUnbounded<int>();
    ready.Writer.TryWrite(1);
    _ = set.Add(ready.Reader);

    var wake = await set.WaitAsync(TimeSpan.Zero);

    await Assert.That(hooked.Added).IsTrue().Because("precondition: the source was added while the set read its sources");
    await Assert.That(wake.Reason).IsEqualTo(WakeReason.Source);
    await Assert.That(wake.Ready).IsEqualTo(2UL).Because("the pass reads the sources it started with; the one added joins the next");
  }

  /// <summary>A reader whose first wait, made while the set arms its sources, runs the given add.</summary>
  private sealed class AddsASourceOnItsFirstWait(Action add) : ChannelReader<int> {
    public bool Added { get; private set; }

    public override bool TryRead(out int item) {
      item = 0;
      return false;
    }

    public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) {
      if (!Added) {
        Added = true;
        add();
      }
      return new ValueTask<bool>(new TaskCompletionSource<bool>().Task);
    }
  }
}
