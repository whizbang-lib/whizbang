// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Configuration;

/// <summary>
/// When the time to live of a scheduled ephemeral event starts (#3407): an event dispatched with a future
/// <c>ScheduledFor</c> is stored at once and delivered later, and its expiry is dated from one of the two.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events#a-scheduled-events-time-to-live</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/RetentionSettingsBridgeTests.cs:ScheduledTimeToLiveStart_PublishesWhetherTheClockStartsWhenStoredAsync</tests>
public enum ScheduledTimeToLiveStart {
  /// <summary>
  /// The default: the clock starts when the event is due (<c>scheduled_for</c>). Until then the event does not exist for
  /// its consumers, so it cannot expire before it is delivered.
  /// </summary>
  WhenDue = 0,

  /// <summary>The clock starts when the event is stored, whenever it is due: the behavior before #3407.</summary>
  WhenStored = 1,
}
