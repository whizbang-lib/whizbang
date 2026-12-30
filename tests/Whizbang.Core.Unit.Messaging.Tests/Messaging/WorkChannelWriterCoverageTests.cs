// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The two wake signals of <see cref="WorkChannelWriter"/>: each one calls its own subscribers and no others.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/WorkChannelWriter.cs</code-under-test>
[Category("Messaging")]
public class WorkChannelWriterCoverageTests {

  /// <summary>
  /// The claim loop claims at once only because this event fires; a signal that reached no subscriber would leave
  /// newly stored rows waiting for the next poll.
  /// </summary>
  [Test]
  public async Task SignalNewWorkAvailable_InvokesTheSubscribedHandlerAsync() {
    var writer = new WorkChannelWriter();
    var work = 0;
    var perspective = 0;
    writer.OnNewWorkAvailable += () => work++;
    writer.OnNewPerspectiveWorkAvailable += () => perspective++;

    writer.SignalNewWorkAvailable();

    await Assert.That(work).IsEqualTo(1)
      .Because("the subscriber must actually be called, not just have its receiver evaluated");
    await Assert.That(perspective).IsEqualTo(0)
      .Because("the new-work signal is not the perspective signal");
  }

  /// <summary>
  /// The perspective worker wakes up only because this event fires; a null-conditional invoke that
  /// silently no-ops (rather than actually calling the subscriber) would leave a genuinely subscribed
  /// worker asleep, and perspective work would stall until an unrelated poll happened to notice it.
  /// </summary>
  [Test]
  public async Task SignalNewPerspectiveWorkAvailable_InvokesTheSubscribedHandlerAsync() {
    var writer = new WorkChannelWriter();
    var work = 0;
    var perspective = 0;
    writer.OnNewWorkAvailable += () => work++;
    writer.OnNewPerspectiveWorkAvailable += () => perspective++;

    writer.SignalNewPerspectiveWorkAvailable();

    await Assert.That(perspective).IsEqualTo(1)
      .Because("the subscriber must actually be called, not just have its receiver evaluated");
    await Assert.That(work).IsEqualTo(0)
      .Because("the perspective signal is not the new-work signal");
  }
}
