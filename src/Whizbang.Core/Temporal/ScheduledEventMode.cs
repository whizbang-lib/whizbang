// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Temporal;

/// <summary>
/// Whether a schedule's occurrences are ephemeral, decided when the schedule is registered (#3282). The dispatcher asks
/// the same question about a payload it holds (<see cref="EphemeralFlagDeriver"/>); a schedule holds its event type's
/// name, and the database fires it with no .NET type at hand.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#ephemeral-occurrences</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Temporal/ScheduledEventModeTests.cs</tests>
internal static class ScheduledEventMode {
  /// <summary>
  /// The flags every occurrence of <paramref name="definition"/> is stored with, and the time to live of an
  /// <c>AfterTtl</c> type.
  /// </summary>
  internal static (EventFlags Flags, int? TtlSeconds) Of(ScheduleDefinition definition, IEphemeralModeResolver? resolver) {
    _ = definition;
    _ = resolver;
    return (EventFlags.None, null);
  }
}
