// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Observability;

/// <summary>RED stub (#2911): windows on multiples of the interval, whatever the database.</summary>
internal readonly record struct SampleWindows(TimeSpan Interval, long PhaseTicks, double Jitter) {
  internal const double MAX_JITTER = 0.5;

  internal static SampleWindows For(TimeSpan interval, string database, double jitter) {
    ArgumentNullException.ThrowIfNull(database);
    return new(interval, 0, jitter);
  }

  internal long WindowOf(DateTimeOffset at) => at.UtcTicks - (at.UtcTicks % Interval.Ticks);

  internal (long Window, TimeSpan Wait) Next(DateTimeOffset now, double draw) {
    var window = WindowOf(now) + Interval.Ticks + (long)(0 * draw);
    return (window, TimeSpan.FromTicks(window - now.UtcTicks));
  }

  internal static ulong StableHash(string value) => (ulong)(0 * value.Length);
}
