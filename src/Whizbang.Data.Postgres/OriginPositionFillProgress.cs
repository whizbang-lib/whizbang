// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// #3256: whether the origin-position fill is making progress. Each fill cycle reads, per origin, how many received events
/// still hold no position; an origin whose count has not moved for <see cref="STALLED_AFTER_CYCLES"/> cycles in a row is
/// stalled, and the cycle reports it as no progress (a counter every cycle, a warning once per stall), so a count that sits
/// still while the fill keeps asking reads as stuck rather than as work under way. Registered as a singleton by the Postgres
/// driver, so it spans cycles; a step with none keeps its own.
/// </summary>
/// <docs>resilience/stream-integrity#a-fill-that-makes-no-progress</docs>
/// <tests>tests/Whizbang.Data.Tests/OriginPositionFillProgressTests.cs</tests>
public sealed class OriginPositionFillProgress {
  /// <summary>The cycles in a row an origin's count reads the same before it is reported stalled.</summary>
  public const int STALLED_AFTER_CYCLES = 3;

  private readonly Lock _gate = new();
  private readonly Dictionary<Guid, Reading> _readings = [];

  /// <summary>One origin's count, the cycle that first read it, and the cycles in a row that read it.</summary>
  private readonly record struct Reading(long Unfilled, DateTimeOffset Since, int Cycles);

  /// <summary>Records one cycle's counts and returns the origins stalled at it.</summary>
  /// <param name="unfilled">Each origin's count of received events without a position, read this cycle.</param>
  /// <param name="now">The cycle's clock.</param>
  /// <returns>The stalled origins, in id order.</returns>
  public IReadOnlyList<OriginPositionFillStall> Observe(IReadOnlyList<(Guid OriginServiceId, long Unfilled)> unfilled, DateTimeOffset now) {
    ArgumentNullException.ThrowIfNull(unfilled);
    lock (_gate) {
      var seen = new HashSet<Guid>();
      var stalls = new List<OriginPositionFillStall>();
      foreach (var (origin, count) in unfilled) {
        if (count <= 0 || !seen.Add(origin)) {
          continue;
        }
        var reading = _readings.TryGetValue(origin, out var last) && last.Unfilled == count
          ? last with { Cycles = last.Cycles + 1 }
          : new Reading(count, now, 1);
        _readings[origin] = reading;
        if (reading.Cycles >= STALLED_AFTER_CYCLES) {
          stalls.Add(new OriginPositionFillStall(origin, count, reading.Since, reading.Cycles));
        }
      }
      foreach (var gone in _readings.Keys.Where(origin => !seen.Contains(origin)).ToList()) {
        _readings.Remove(gone);
      }
      return [.. stalls.OrderBy(s => s.OriginServiceId)];
    }
  }
}

/// <summary>#3256: an origin whose count of received events without a position has not moved.</summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="Unfilled">The count, unchanged.</param>
/// <param name="Since">The cycle that first read this count.</param>
/// <param name="Cycles">The cycles in a row that read it.</param>
/// <docs>resilience/stream-integrity#a-fill-that-makes-no-progress</docs>
public readonly record struct OriginPositionFillStall(Guid OriginServiceId, long Unfilled, DateTimeOffset Since, int Cycles) {
  /// <summary>True on the cycle the origin is first reported stalled; false on the cycles after it.</summary>
  public bool NewlyStalled => Cycles == OriginPositionFillProgress.STALLED_AFTER_CYCLES;
}
