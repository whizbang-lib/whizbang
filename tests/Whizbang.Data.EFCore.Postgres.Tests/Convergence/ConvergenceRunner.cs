// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>Where a pair ended.</summary>
internal enum ConvergenceOutcome {
  /// <summary>Sealed to the origin's sealable head.</summary>
  Sealed,

  /// <summary>Stopped short of it, every remaining blocker named by the census.</summary>
  Stopped,
}

/// <summary>A liveness finding (#3010): work that repeats without progress, or traffic that must not become work.</summary>
[Flags]
internal enum LivenessFinding {
  /// <summary>Nothing.</summary>
  None = 0,

  /// <summary>Progress still changed in the last cycles of a run as long as the run allows: no fixed point.</summary>
  NoFixedPoint = 1,

  /// <summary>At the end of the run, progress stood still and churn still moved (an attempt counter, an answer count, an
  /// ask's time, a walk's cursor): work that repeats without advancing or escalating.</summary>
  RepeatsWithoutProgress = 2,

  /// <summary>At the end of the run, the consumer sent the same work ask (same kind, range, cursor and subjects) in more
  /// than one cycle. The audit's scheduled windowed ask is a heartbeat and does not count.</summary>
  RepeatedAsk = 4,

  /// <summary>A redelivered event the consumer already stored was taken as new, dispatchable inbox work (#3007).</summary>
  IntegrityTrafficBecameHandlerWork = 8,

  /// <summary>The consumer sent the same work ask more than once within one cycle (#2992, #3016): one request per origin,
  /// subjects and kind per cycle is the rule.</summary>
  DuplicateAskWithinACycle = 16,

  /// <summary>
  /// An event was asked of its origin more often than the unknown-answer bound allows (#3015): after
  /// <c>UnknownAnswersBeforeResolution</c> unknown answers, the asks of a run of N cycles may number at most log2(N) + 1,
  /// which a limit or an exponential back-off satisfies and a daily re-ask does not.
  /// </summary>
  AskedPastTheBound = 32,

  /// <summary>The same escalation to an operator was raised in more than one cycle (#3015): an event escalates once.</summary>
  EscalatedMoreThanOnce = 64,

  /// <summary>
  /// A CONFIRMED integrity gap was warned about for a window the consumer held completely (#3045): every event the origin
  /// wrote in it, of the warned type and tenant, was held under the origin's id, archived or excluded when the warning was
  /// logged. Judged by <see cref="ConvergenceGapAlarms"/> from the stores' rows, never from the engine's counts.
  /// </summary>
  FalseGapAlarm = 128,

  /// <summary>
  /// The consumer's deduplication remembered an event the origin wrote that the consumer did not hold in any form (not
  /// stored, archived, in its inbox, dead-lettered or excluded), in the state the run began in or after any cycle (#3044):
  /// a deduplication row the engine committed without its event, or kept after removing it. Every redelivery and repair
  /// of such an event is a duplicate to a store that trusts deduplication.
  /// </summary>
  RememberedButNotHeld = 256,

  /// <summary>
  /// The same warning (or worse) was logged in two or more cycles in which the pair made no progress (#3010, #3015): the
  /// engine says something is wrong and says it again with nothing changing. Only a warning
  /// <see cref="ConvergenceWarnings.Allowlist"/> names as repeating by design is exempt.
  /// </summary>
  WarnsWithoutProgress = 512,

  /// <summary>
  /// The type-level fold of a window mismatches and the stream-level drill-down names no stream (#3034, #3037): the pair
  /// did not seal, and in the run's last cycles the consumer's audit drilled down to stream level while no repair, no
  /// position ask and no whole-stream ask named anything. The two folds disagree with no stream to show for it, so nothing
  /// more is asked and the seal never passes the window.
  /// </summary>
  DrillDownNamedNoStream = 1024,

  /// <summary>
  /// A step threw in two consecutive cycles (#3087, #3068): it never does its work, while the maintenance worker isolates it
  /// and every other step goes on. A step that throws once and then succeeds is no finding.
  /// </summary>
  MaintenanceStepFailed = 2048,
}

/// <summary>The verdict a scenario asserts: how the pair ended, the first blocker, liveness findings, whether anything
/// below the seal differs, and what the run's capabilities found (#3010).</summary>
internal sealed record ConvergenceVerdict(
    ConvergenceOutcome Outcome, BlockerKind? FirstBlocker, LivenessFinding Liveness, bool SealedOverDifference,
    CapabilityFinding Capability = CapabilityFinding.None) {
  /// <summary>Sealed to the origin's head, nothing sealed over, and liveness clean: what every scenario asserts (#3010).</summary>
  public static ConvergenceVerdict Converges { get; } = new(ConvergenceOutcome.Sealed, null, LivenessFinding.None, false);

  /// <summary>
  /// The verdict a census and a run's liveness findings make: sealed when the seal reached the origin's sealable head, the
  /// first blocker of a stopped pair, and whether the seal is over a difference (#3014): a blocker below the seal, or, on
  /// a sealed pair, a blocker the census could not position, which the seal may have passed. A blocker positioned at or
  /// above the seal was not passed by it.
  /// </summary>
  public static ConvergenceVerdict Of(PairCensus census, LivenessFinding liveness) {
    ArgumentNullException.ThrowIfNull(census);
    return new ConvergenceVerdict(
      census.Sealed ? ConvergenceOutcome.Sealed : ConvergenceOutcome.Stopped,
      census.Sealed ? null : census.FirstBlocker,
      liveness,
      census.BelowSeal.Count > 0 || (census.Sealed && census.Blockers.Any(b => b.Position is null)));
  }


  /// <inheritdoc />
  public override string ToString() =>
    $"{Outcome}{(FirstBlocker is { } b ? " at " + b : "")}, liveness {Liveness}{(SealedOverDifference ? ", SEALED OVER A DIFFERENCE" : "")}"
    + (Capability == CapabilityFinding.None ? "" : $", capability findings {Capability}");
}

/// <summary>A convergence run's result: the verdict, the census, and the report that explains both.</summary>
internal sealed record ConvergenceResult(
    string Pair, ConvergenceVerdict Verdict, PairCensus Census, int FixedPointCycle, IReadOnlyList<string> CycleLog, string Report);

/// <summary>How a run is bounded.</summary>
/// <param name="MaxCycles">Cycles a run may take. Long enough for every bounded escalation the defaults hold (an unknown
/// answer's bound, a repair's attempt budget, a give-up's re-arm) to happen inside it.</param>
/// <param name="QuietCycles">Consecutive cycles that change neither progress nor churn: the pair is quiescent.</param>
/// <param name="TailCycles">The cycles at the end of a run that never went quiet, judged for liveness.</param>
/// <param name="CycleLength">How far the clock moves per cycle: a day, so every daily re-ask, back-off and re-check
/// interval falls due.</param>
/// <param name="Capabilities">#3010: what the run lives with besides its history (<see cref="ConvergenceCapabilities"/>). Their
/// disturbed cycles come first and are added to <paramref name="MaxCycles"/>, and none of them counts toward quiescence.</param>
internal sealed record ConvergenceRunOptions(
    int MaxCycles = 20, int QuietCycles = 2, int TailCycles = 3, TimeSpan? CycleLength = null,
    IReadOnlyList<ConvergenceCapability>? Capabilities = null) {
  /// <summary>The clock's step.</summary>
  public TimeSpan Step => CycleLength ?? TimeSpan.FromDays(1);

  /// <summary>The capabilities, none when unset.</summary>
  public IReadOnlyList<ConvergenceCapability> With => Capabilities ?? [];

  /// <summary>The cycles the capabilities disturb, from the first.</summary>
  public int Disturbed => With.Count == 0 ? 0 : With.Max(c => c.DisturbedCycles);
}

/// <summary>
/// Runs a pair's engine to its fixed point (#3010): the convergence cycle (<see cref="ConvergenceCycle"/>) repeats, the clock
/// a day further each time, until the pair is quiescent (<see cref="ConvergenceRunOptions.QuietCycles"/> cycles in a row
/// change neither progress nor churn, <see cref="PairState"/>) or the run's cycles are spent. A run that never went quiet is
/// judged by its last <see cref="ConvergenceRunOptions.TailCycles"/> cycles: progress there means no fixed point; churn with
/// no progress means work that repeats without advancing or escalating; a work ask sent unchanged in two of them is a
/// repeated ask. Finally the census (<see cref="ConvergenceCensus"/>) says where the pair ended and why.
/// </summary>
internal static class ConvergenceRunner {
  /// <summary>Runs <paramref name="pair"/> to its fixed point and takes its census.</summary>
  public static async Task<ConvergenceResult> RunAsync(ConvergencePair pair, ConvergenceRunOptions? options = null) {
    options ??= new ConvergenceRunOptions();
    // A pair run again (a scenario that changes it between runs) numbers its cycles from 1 again: only the lines this run
    // logged are judged, or an earlier run's warnings and escalations count against this one under the same cycle numbers.
    var firstLine = pair.Logs.Entries.Count;
    var log = new List<string>();
    var liveness = LivenessFinding.None;
    var state = await PairState.ReadAsync(pair);
    var cycles = new List<(int Cycle, bool Progressed, IReadOnlyList<string> Churn, List<string> Asks, DrillDownTally DrillDown)>();
    var quiet = 0;
    var lastProgress = 0;
    var duplicates = new List<string>();
    // A state a run has been in before is not progress: a give-up that is re-armed and gives up again returns the pair to
    // where it was, and only a state never seen counts as moving forward.
    var seen = new HashSet<string>(StringComparer.Ordinal) { state.ProgressKey };
    var askedIn = new Dictionary<Guid, List<int>>();
    var remembered = new List<string>();
    // #3087: a step that throws is recorded and the cycle goes on, as the maintenance worker runs it; one that throws in two
    // consecutive cycles is a finding.
    var failingInARow = new Dictionary<string, int>(StringComparer.Ordinal);
    var stepsFailed = new List<string>();
    async Task rememberedAsync(int cycle) {
      foreach (var id in await ConvergenceCensus.RememberedButNotHeldAsync(pair)) {
        remembered.Add($"{id} remembered by deduplication and not held {(cycle == 0 ? "when the run began" : $"after cycle {cycle}")}");
      }
    }
    await rememberedAsync(0);
    foreach (var capability in options.With) {
      await capability.PrepareAsync(pair);
    }
    for (var cycle = 1; cycle <= options.MaxCycles + options.Disturbed && quiet < options.QuietCycles; cycle++) {
      var sent = AskCounts.Of(pair);
      var next = await _cycleAsync(pair, cycle, options, (name, failure) => _recordStep(failingInARow, stepsFailed, cycle, name, failure));
      foreach (var id in pair.Harness.PositionAsks().Skip(sent.Positions).SelectMany(a => a.EventIds).Distinct()) {
        if (!askedIn.TryGetValue(id, out var askedCycles)) {
          askedCycles = [];
          askedIn[id] = askedCycles;
        }
        askedCycles.Add(cycle);
      }
      var asks = _askKeys(pair, sent).Where(a => !a.Heartbeat).Select(a => a.Key).ToList();
      duplicates.AddRange(asks.GroupBy(a => a).Where(g => g.Count() > 1).Select(g => $"{g.Key} ({g.Count()} times in cycle {cycle})"));
      var changed = next.ProgressChangedSince(state);
      var revisited = changed.Count > 0 && !seen.Add(next.ProgressKey);
      IReadOnlyList<string> progressed = revisited ? [] : changed;
      IReadOnlyList<string> churn = revisited ? [.. next.ChurnChangedSince(state).Concat(changed.Select(t => t + " (back to an earlier state)")).Distinct()]
        : next.ChurnChangedSince(state);
      log.Add($"cycle {cycle} ({pair.Clock.GetUtcNow():yyyy-MM-dd}): " +
              (progressed.Count == 0 ? "no progress" : "progress in " + string.Join(", ", progressed)) +
              (churn.Count == 0 ? "" : "; churn in " + string.Join(", ", churn)));
      cycles.Add((cycle, progressed.Count > 0, churn, asks, DrillDownTally.Of(pair, sent)));
      await rememberedAsync(cycle);
      quiet = progressed.Count == 0 && churn.Count == 0 && cycle > options.Disturbed ? quiet + 1 : 0;
      lastProgress = progressed.Count > 0 ? cycle : lastProgress;
      state = next;
    }

    var churned = new List<string>();
    var repeated = new List<string>();
    var tail = cycles.TakeLast(options.TailCycles).ToList();
    if (quiet < options.QuietCycles) {
      if (tail.Any(c => c.Progressed)) {
        liveness |= LivenessFinding.NoFixedPoint;
      } else {
        liveness |= LivenessFinding.RepeatsWithoutProgress;
        churned.AddRange(tail.SelectMany(c => c.Churn).Distinct());
      }
    }
    // A work ask sent again unchanged at the end of the run repeats without progress, whether or not the store moved: a
    // drill-down that finds nothing to record every audit leaves no trace in the tables.
    if ((liveness & LivenessFinding.NoFixedPoint) == 0) {
      repeated.AddRange(tail.SelectMany(c => c.Asks.Distinct().Select(a => (c.Cycle, Ask: a)))
        .GroupBy(x => x.Ask).Where(g => g.Count() > 1)
        .Select(g => $"{g.Key} (cycles {string.Join(", ", g.Select(x => x.Cycle))})"));
      if (repeated.Count > 0) {
        liveness |= LivenessFinding.RepeatedAsk;
      }
    }
    if (duplicates.Count > 0) {
      liveness |= LivenessFinding.DuplicateAskWithinACycle;
    }
    if (pair.Harness.DispatchableRedeliveries.Count > 0) {
      liveness |= LivenessFinding.IntegrityTrafficBecameHandlerWork;
    }
    var bound = pair.Harness.Options.OriginPositionFill.UnknownAnswersBeforeResolution;
    var allowed = (int)Math.Floor(Math.Log2(Math.Max(cycles.Count, 1))) + 1;
    var pastTheBound = askedIn.Where(a => a.Value.Count - bound > allowed)
      .Select(a => $"{a.Key} asked in {a.Value.Count} of {cycles.Count} cycles (bound {bound}, then at most {allowed} more)").ToList();
    if (pastTheBound.Count > 0) {
      liveness |= LivenessFinding.AskedPastTheBound;
    }
    var thisRun = pair.Logs.Entries.Skip(firstLine).ToList();
    var escalations = thisRun
      .Where(e => e.Level >= LogLevel.Warning && e.Message.Contains("until an operator excludes them", StringComparison.Ordinal))
      .GroupBy(e => e.Message).Where(g => g.Select(e => e.Cycle).Distinct().Count() > 1)
      .Select(g => $"{g.Select(e => e.Cycle).Distinct().Count()} cycles: {g.Key}").ToList();
    if (escalations.Count > 0) {
      liveness |= LivenessFinding.EscalatedMoreThanOnce;
    }
    if (pair.FalseGapAlarms.Count > 0) {
      liveness |= LivenessFinding.FalseGapAlarm;
    }
    if (remembered.Count > 0) {
      liveness |= LivenessFinding.RememberedButNotHeld;
    }
    if (stepsFailed.Count > 0) {
      liveness |= LivenessFinding.MaintenanceStepFailed;
    }
    // #3010: a warning logged again in cycles that moved nothing; a disturbed cycle is never one of them.
    var stillCycles = cycles.Where(c => !c.Progressed && c.Cycle > options.Disturbed).Select(c => c.Cycle).ToHashSet();
    var warned = ConvergenceWarnings.Find(thisRun, stillCycles, ConvergenceWarnings.Allowlist).Select(w => w.ToString()).ToList();
    if (warned.Count > 0) {
      liveness |= LivenessFinding.WarnsWithoutProgress;
    }

    var census = await ConvergenceCensus.TakeAsync(pair);
    var drillDowns = tail.ConvertAll(c => c.DrillDown);
    if (DrillDownTally.NamedNoStream(drillDowns, census.Sealed)) {
      liveness |= LivenessFinding.DrillDownNamedNoStream;
      escalations.Add(
        "drill-down named no stream: the type fold mismatched and the consumer drilled down to stream level in cycles "
        + $"{string.Join(", ", tail.Where(c => c.DrillDown.DrillDowns > 0).Select(c => c.Cycle))}, and nothing named a stream "
        + "in the last cycles (#3034, #3037)");
    }
    var found = CapabilityFinding.None;
    foreach (var capability in options.With) {
      found |= await capability.JudgeAsync(pair, census);
    }
    var verdict = ConvergenceVerdict.Of(census, liveness) with { Capability = found };
    var fixedPoint = (liveness & LivenessFinding.NoFixedPoint) != 0 ? 0 : lastProgress + 1;
    var report = _report(pair, verdict, census, fixedPoint, log, churned, repeated,
      [.. duplicates, .. pastTheBound, .. escalations, .. remembered.Take(4), .. warned, .. stepsFailed,
       .. options.With.SelectMany(c => c.Notes)]);
    return new ConvergenceResult(pair.Name, verdict, census, fixedPoint, log, report);
  }

  /// <summary>
  /// One convergence cycle, numbered <paramref name="cycle"/>: the clock a step further, every step once, the pair's state
  /// after it. For a scenario that changes the pair between cycles, as an origin rewriting its history does.
  /// </summary>
  public static Task<PairState> CycleAsync(ConvergencePair pair, int cycle, ConvergenceRunOptions? options = null) =>
    _cycleAsync(pair, cycle, options ?? new ConvergenceRunOptions());

  private static async Task<PairState> _cycleAsync(
      ConvergencePair pair, int cycle, ConvergenceRunOptions options, Action<string, Exception?>? onStep = null) {
    pair.Logs.Cycle = cycle;
    pair.Cycle = cycle;
    pair.Clock.Advance(options.Step);
    foreach (var capability in options.With) {
      await capability.BeforeCycleAsync(pair, cycle);
    }
    foreach (var step in ConvergenceCycle.Steps) {
      var runs = true;
      foreach (var capability in options.With) {
        runs &= await capability.BeforeStepAsync(pair, cycle, step);
      }
      if (!runs) {
        continue;
      }
      Exception? failure = null;
      try {
        await step.RunAsync(pair);
      } catch (Exception ex) when (onStep is not null && ex is not OperationCanceledException) {
        failure = ex;
      }
      onStep?.Invoke(step.Name, failure);
      foreach (var capability in options.With) {
        await capability.AfterStepAsync(pair, cycle, step);
      }
    }
    foreach (var capability in options.With) {
      await capability.AfterCycleAsync(pair, cycle);
    }
    return await PairState.ReadAsync(pair);
  }

  /// <summary>
  /// #3087: records a step's run in <paramref name="cycle"/>: a success clears its streak; a failure lengthens it, and the
  /// second in a row is noted once, naming the step and what it threw.
  /// </summary>
  private static void _recordStep(Dictionary<string, int> inARow, List<string> failed, int cycle, string name, Exception? failure) {
    if (failure is null) {
      _ = inARow.Remove(name);
      return;
    }
    var streak = inARow.GetValueOrDefault(name) + 1;
    inARow[name] = streak;
    if (streak == 2) {
      failed.Add($"maintenance step failed: {name} threw in cycles {cycle - 1} and {cycle}: {failure.GetType().Name}: {failure.Message}");
    }
  }

  /// <summary>
  /// One cycle's stream-level drill-downs and what named a stream in it (#3034, #3037). A drill-down is the audit's windowed
  /// stream-level ask that names no stream, the first page or a page after it: the consumer sends it only when a window's
  /// type-level fold mismatched. What names a stream is a repair (a redelivery request), an origin-position ask, a
  /// whole-stream ask (a stream-level ask that lists its streams), or an origin's stream-level answer that names a stream it
  /// cannot compare (#3054), which the consumer records.
  /// </summary>
  internal readonly record struct DrillDownTally(int DrillDowns, int Named) {
    /// <summary>The cycle's tally: the asks the consumer sent past <paramref name="since"/>.</summary>
    public static DrillDownTally Of(ConvergencePair pair, AskCounts since) {
      var manifests = pair.Harness.ManifestAskRequests().Skip(since.Manifests).Where(m => m.Level == Whizbang.Core.Messaging.ManifestLevel.Streams).ToList();
      return new DrillDownTally(
        manifests.Count(m => m.Windowed && !m.Recheck && (m.StreamIds is null || m.StreamIds.Count == 0)),
        manifests.Count(m => m.StreamIds is { Count: > 0 })
          + pair.Harness.RedeliveryRequests().Count - since.Redeliveries
          + pair.Harness.PositionAsks().Count - since.Positions
          + pair.Harness.ManifestAnswers().Skip(since.Answers).Count(a => a.UncomparableStreamIds is { Count: > 0 }));
    }

    /// <summary>
    /// Whether a run ended on a drill-down that names no stream: the pair did not seal, the consumer drilled down in one of
    /// the run's last cycles, and nothing named a stream in any of them.
    /// </summary>
    public static bool NamedNoStream(IReadOnlyList<DrillDownTally> tail, bool sealedToHead) =>
      !sealedToHead && tail.Any(c => c.DrillDowns > 0) && tail.All(c => c.Named == 0);
  }

  /// <summary>How many asks of each kind the consumer had sent at one moment, and answers the origin had sent (#3054): a
  /// cycle's asks are those past it, kind by kind.</summary>
  internal readonly record struct AskCounts(int Manifests, int Redeliveries, int Positions, int Answers = 0) {
    public static AskCounts Of(ConvergencePair pair) =>
      new(pair.Harness.ManifestAskRequests().Count, pair.Harness.RedeliveryRequests().Count, pair.Harness.PositionAsks().Count,
        pair.Harness.ManifestAnswers().Count);
  }

  /// <summary>
  /// Every ask the consumer sent after <paramref name="since"/>, as a key that holds what makes two asks the same (kind,
  /// range, cursor, subjects, and a redelivery's tenant, since a bulk backfill asks a type's window once per tenant), and whether it is the audit's scheduled windowed ask: one per window per audit by design, a
  /// heartbeat. Each kind is taken past its own count (#3016): taken past the total of one list of all three kinds, each
  /// cycle's new manifest asks shifted the boundary, and requests of the other kinds sent in earlier cycles were counted
  /// again as this cycle's.
  /// </summary>
  private static List<(string Key, bool Heartbeat)> _askKeys(ConvergencePair pair, AskCounts since) {
    var keys = new List<(string, bool)>();
    keys.AddRange(pair.Harness.ManifestAskRequests().Skip(since.Manifests).Select(m => (
      $"manifest {m.Level} windowed={m.Windowed} since={m.SinceSequence} until={_n(m.UntilSequence)} narrowing={_n(m.NarrowingUntil)} " +
      $"resume={m.ResumeAfterStreamId} recheck={m.Recheck} types=[{_join(m.EventTypes)}] streams=[{_join(m.StreamIds)}]",
      m.Level == Whizbang.Core.Messaging.ManifestLevel.Types && m.Windowed && !m.Recheck && m.NarrowingUntil is null
        && m.ResumeAfterStreamId is null && (m.StreamIds is null || m.StreamIds.Count == 0))));
    keys.AddRange(pair.Harness.RedeliveryRequests().Skip(since.Redeliveries).Select(r => (
      $"redelivery tenant={r.TenantScope ?? "-"} types=[{_join(r.EventTypes)}] streams=[{_join(r.StreamIds)}] events=[{_join(r.EventIds)}] " +
      $"from={_n(r.FromCommitSequence)} to={_n(r.ToCommitSequence)} window={r.BackfillWindow}", false)));
    keys.AddRange(pair.Harness.PositionAsks().Skip(since.Positions).Select(p => ($"positions events=[{_join(p.EventIds)}]", false)));
    return keys;
  }

  private static string _n(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

  private static string _join<T>(IEnumerable<T>? values) =>
    values is null ? "" : string.Join(",", values.Select(v => v?.ToString()).Order(StringComparer.Ordinal));

  private static string _report(ConvergencePair pair, ConvergenceVerdict verdict, PairCensus census, int fixedPoint,
      List<string> log, List<string> churned, List<string> repeated, List<string> duplicates) {
    var r = new StringBuilder();
    r.AppendLine(CultureInfo.InvariantCulture, $"== convergence: {pair.Name}");
    r.AppendLine(CultureInfo.InvariantCulture, $"verdict: {verdict}");
    var reached = fixedPoint > 0 ? $"fixed point after cycle {fixedPoint}" : "no fixed point";
    r.AppendLine(CultureInfo.InvariantCulture,
      $"seal {census.Seal}, sealable head {census.SealableHead}, origin head {census.OriginHead}; {reached}");
    if (census.BelowSeal.Count > 0) {
      r.AppendLine(CultureInfo.InvariantCulture, $"SEALED OVER {census.BelowSeal.Count} difference(s):");
      _items(r, census.BelowSeal);
    }
    if (census.Blockers.Count > 0) {
      var unpositioned = census.Blockers.Count(b => b.Position is null);
      var heading = $"blocking ({census.Blockers.Count}), first: {census.FirstBlocker}";
      if (census.Sealed) {
        heading = unpositioned > 0
          ? $"SEALED PAST {unpositioned} event(s) nobody positioned, placed or excluded (#3014); {census.Blockers.Count} blocker(s) in all:"
          : $"sealed to the sealable head; {census.Blockers.Count} blocker(s) at or above the seal, in history no epoch has closed over yet:";
      }
      r.AppendLine(heading);
      foreach (var group in census.Blockers.GroupBy(b => b.Kind)) {
        r.AppendLine(CultureInfo.InvariantCulture, $"  {group.Key}: {group.Count()}");
        _items(r, [.. group.Take(3)]);
      }
    }
    if (churned.Count > 0) {
      r.AppendLine(CultureInfo.InvariantCulture, $"repeats without progress in: {string.Join(", ", churned.Distinct())}");
    }
    foreach (var ask in repeated.Take(5)) {
      r.AppendLine(CultureInfo.InvariantCulture, $"repeated ask: {ask}");
    }
    foreach (var finding in duplicates.Distinct().Take(24)) {
      r.AppendLine(CultureInfo.InvariantCulture, $"liveness: {finding}");
    }
    if (pair.Harness.DispatchableRedeliveries.Count > 0) {
      r.AppendLine(CultureInfo.InvariantCulture,
        $"integrity traffic became handler work: {pair.Harness.DispatchableRedeliveries.Count} redelivered event(s) already stored were queued as dispatchable inbox rows");
    }
    foreach (var alarm in pair.FalseGapAlarms.Take(8)) {
      r.AppendLine(CultureInfo.InvariantCulture, $"false gap alarm: {alarm}");
    }
    foreach (var note in census.Notes) {
      r.AppendLine(CultureInfo.InvariantCulture, $"note: {note}");
    }
    foreach (var line in log) {
      r.AppendLine(line);
    }
    foreach (var warning in pair.Logs.Entries.Where(e => e.Level >= LogLevel.Warning)
               .GroupBy(e => (e.Category, e.Message)).Take(15)) {
      r.AppendLine(CultureInfo.InvariantCulture,
        $"engine warning (cycles {string.Join(",", warning.Select(e => e.Cycle).Distinct().Take(6))}, {_short(warning.Key.Category)}): {warning.Key.Message}");
    }
    var lastCycle = pair.Logs.Entries.Count == 0 ? 0 : pair.Logs.Entries.Max(e => e.Cycle);
    // The first cycle, where the pair meets the engine, and the last, where it ended up.
    foreach (var entry in pair.Logs.Entries.Where(e => (e.Cycle == 1 || e.Cycle == lastCycle) && e.Level >= LogLevel.Information)
               .GroupBy(e => (e.Cycle, e.Message)).Select(g => g.First()).Take(40)) {
      r.AppendLine(CultureInfo.InvariantCulture, $"engine (cycle {entry.Cycle}, {entry.Level}, {_short(entry.Category)}): {entry.Message}");
    }
    return r.ToString();
  }

  private static void _items(StringBuilder r, IReadOnlyList<CensusItem> items) {
    foreach (var i in items) {
      r.AppendLine(CultureInfo.InvariantCulture,
        $"    {i.Kind} event {i.EventId} stream {i.StreamId} {CensusTypes.Short(i.EventType)} at {_n(i.Position)}: {i.Detail}");
    }
  }

  private static string _short(string category) => category[(category.LastIndexOf('.') + 1)..];
}

/// <summary>Type names as the report prints them.</summary>
internal static class CensusTypes {
  /// <summary>The type's simple name.</summary>
  public static string Short(string type) {
    var name = type.Split(',')[0].Trim();
    return name[(name.LastIndexOf('.') + 1)..];
  }
}
