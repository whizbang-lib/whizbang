// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The wake signal of <see cref="NewWorkSignal"/>: raising it calls its subscribers.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/NewWorkSignal.cs</code-under-test>
[Category("Messaging")]
public class NewWorkSignalCoverageTests {

  /// <summary>
  /// The claim loop claims at once only because this event fires; a signal that reached no subscriber would leave
  /// newly stored rows waiting for the next poll.
  /// </summary>
  [Test]
  public async Task SignalNewWorkAvailable_InvokesTheSubscribedHandlerAsync() {
    var writer = new NewWorkSignal();
    var work = 0;
    writer.OnNewWorkAvailable += () => work++;

    writer.SignalNewWorkAvailable();

    await Assert.That(work).IsEqualTo(1)
      .Because("the subscriber must actually be called, not just have its receiver evaluated");
  }
}
