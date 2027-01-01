// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.ConsumerLocal;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>What a capability found that the census and the liveness detectors do not (#3010).</summary>
[Flags]
internal enum CapabilityFinding {
  /// <summary>Nothing.</summary>
  None = 0,

  /// <summary>An event delivered live, with its position, was named by a redelivery request or a position ask, or a
  /// stream only live traffic wrote was asked to be redelivered: live traffic became repair work. A live event that rides
  /// along in the redelivery of a stream asked for another reason is reported, not found.</summary>
  LiveTrafficBecameRepair = 1,

  /// <summary>From the third cycle of live traffic on, the seal stopped short of the sealable head with nothing in the stores
  /// to explain it, though the pair sealed once the traffic ended: the seal did not follow the moving head.</summary>
  SealFellBehindTheMovingHead = 2,

  /// <summary>A side's store latched stream order rule 2 while an instance of a release before the round was live on it
  /// (#2994).</summary>
  GateOpenedBesideAnEarlierRelease = 4,

  /// <summary>Every earlier instance had stopped, yet a side never latched stream order rule 2 (#2994).</summary>
  GateNeverOpened = 8,

  /// <summary>A healthy tenant still has a blocker at the end of the run: one tenant's blocker held the others back.</summary>
  HealthyTenantBlocked = 16,

  /// <summary>The broken tenant's blocker is in the census, yet the engine recorded nothing about it an operator can see:
  /// no ledger row, no divergence report, no unknown answer, no warning naming it.</summary>
  BrokenTenantNotReported = 32,
}

/// <summary>How a capability judges a run's verdict.</summary>
internal enum CapabilityExpectation {
  /// <summary>The pair converges, as it must without the capability.</summary>
  Converges,

  /// <summary>
  /// The pair converges, or stops with every remaining blocker named by the census (never <see cref="BlockerKind.Unexplained"/>);
  /// in either case nothing is sealed over and liveness is clean. An older peer cannot answer what it does not know, and the
  /// pair may stop there; it must never seal over it or loop on it.
  /// </summary>
  ConvergesOrStopsNamed,
}

/// <summary>
/// A capability of the convergence harness (#3010): something a deployed pair lives with that a static replay of history
/// does not show (traffic, restarts, older releases, tenants, clocks), applied to any era or scenario through hooks the
/// runner calls around each cycle and step. A capability disturbs the pair only in its first cycles
/// (<see cref="DisturbedCycles"/>); the runner then runs the pair to its fixed point as usual, so convergence is judged on
/// the state the disturbance left. Each is deterministic: its schedule is fixed by cycle and its choices by a seed.
/// </summary>
internal abstract class ConvergenceCapability {
  /// <summary>The capability's name in a test's data and the report.</summary>
  public abstract string Name { get; }

  /// <summary>The cycles, from the first, in which it disturbs the pair; none counts toward quiescence.</summary>
  public virtual int DisturbedCycles => 0;

  /// <summary>How a run with it is judged.</summary>
  public virtual CapabilityExpectation Expectation => CapabilityExpectation.Converges;

  /// <summary>What it says in the report: what it did, and what it found.</summary>
  public List<string> Notes { get; } = [];

  /// <summary>Applied once, after the pair is built and before the first cycle.</summary>
  public virtual Task PrepareAsync(ConvergencePair pair) => Task.CompletedTask;

  /// <summary>At the start of a cycle, after the clock moved.</summary>
  public virtual Task BeforeCycleAsync(ConvergencePair pair, int cycle) => Task.CompletedTask;

  /// <summary>Before a step; false skips it, as on an instance whose release has no such step.</summary>
  public virtual Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) => Task.FromResult(true);

  /// <summary>After a step.</summary>
  public virtual Task AfterStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) => Task.CompletedTask;

  /// <summary>At the end of a cycle.</summary>
  public virtual Task AfterCycleAsync(ConvergencePair pair, int cycle) => Task.CompletedTask;

  /// <summary>What it found, judged once the run is over and the census taken.</summary>
  public virtual Task<CapabilityFinding> JudgeAsync(ConvergencePair pair, PairCensus census) => Task.FromResult(CapabilityFinding.None);

  /// <summary>Whether <paramref name="verdict"/> is what a run with it must reach.</summary>
  public bool Accepts(ConvergenceVerdict verdict) => Expectation == CapabilityExpectation.Converges
    ? verdict == ConvergenceVerdict.Converges
    : !verdict.SealedOverDifference && verdict.Liveness == LivenessFinding.None && verdict.Capability == CapabilityFinding.None
      && (verdict.FirstBlocker is not { } first || AcceptsAStopAt(first));

  /// <summary>
  /// For a capability that accepts a stop at a named blocker: the blockers it may stop at. Never
  /// <see cref="BlockerKind.Unexplained"/>. Never <see cref="BlockerKind.LegacyChildPlacedUnderItsLegacyId"/> either, unless
  /// a side runs an earlier release (#3067, round 11): with both sides on this one, the origin names a placed child's id
  /// and the consumer asks for it (migrations 1305 and 1308), so the pair must seal past it. Accepting that stop hid a
  /// re-ask that timed out, and one that never selected a child held alone under its composite's prefix.
  /// </summary>
  protected virtual bool AcceptsAStopAt(BlockerKind first) =>
    first is not (BlockerKind.Unexplained or BlockerKind.LegacyChildPlacedUnderItsLegacyId);

  /// <inheritdoc />
  public override string ToString() => Name;

  /// <summary>Whether a step runs on <paramref name="side"/> ("origin" or "consumer").</summary>
  protected static bool IsOn(ConvergenceStep step, string side) => step.Name.StartsWith(side + ":", StringComparison.Ordinal);
}

/// <summary>The capabilities the harness runs every era and scenario with (#3010), by name.</summary>
internal static class ConvergenceCapabilities {
  /// <summary>Makes each capability afresh: a capability keeps state for one run.</summary>
  public static IReadOnlyDictionary<string, Func<ConvergenceCapability>> All { get; } = new Dictionary<string, Func<ConvergenceCapability>> {
    ["live-traffic"] = () => new LiveTraffic(new LiveTrafficOptions()),
    ["earlier-origin"] = () => new EarlierReleasePeer("origin"),
    ["earlier-consumer"] = () => new EarlierReleasePeer("consumer"),
    ["rolling-deploy"] = () => new RollingDeploy(),
    ["tenants"] = () => new Tenants(),
    ["clock-skew"] = () => new ClockSkew(TimeSpan.FromDays(2)),
    ["restarts"] = () => new Restarts(lose: false),
    ["lost-in-flight"] = () => new Restarts(lose: true),
  };

  /// <summary>A capability by name.</summary>
  public static ConvergenceCapability Make(string name) => All[name]();
}

/// <summary>How live traffic is shaped (#3010).</summary>
/// <param name="Cycles">The cycles it runs in, from the first.</param>
/// <param name="OriginEventsPerCycle">Events the origin writes and delivers live each cycle.</param>
/// <param name="ConsumerEventsPerCycle">Events the consumer writes on streams of its own each cycle.</param>
/// <param name="Seed">Fixes every choice: the same seed writes the same traffic.</param>
/// <param name="ExistingStreamShare">The share of the origin's events appended to streams its history already holds
/// (live on the origin, not archived on the consumer, not purged).</param>
/// <param name="ShortLivedShare">The share written as a short-lived item stream: a start and a completion.</param>
/// <param name="Tenants">The tenants the origin's events are written under, chosen by the seed; null writes tenantless.</param>
/// <param name="EmitBefore">The step the traffic is written before each cycle: by default after the origin's checkpoint and
/// before the consumer's audit, so the audit meets a head its checkpoint has not announced.</param>
internal sealed record LiveTrafficOptions(
    int Cycles = 6, int OriginEventsPerCycle = 12, int ConsumerEventsPerCycle = 4, int Seed = 3010, double ExistingStreamShare = 0.25,
    double ShortLivedShare = 0.25, IReadOnlyList<string?>? Tenants = null, string EmitBefore = "consumer: audit");

/// <summary>
/// Live traffic during the run (#3010): before the consumer's audit in each of the first cycles, the origin writes new events
/// (entries on streams old and new, short-lived item streams) and delivers them live with their position and stream version,
/// and the consumer writes events of its own. Convergence is then proven under ongoing writes, and no live event may become
/// repair work (<see cref="CapabilityFinding.LiveTrafficBecameRepair"/>). Delivery is immediate: an event in flight while the
/// consumer audits is not simulated, because the settle window that protects it is measured on the database's clock, which
/// a run cannot move, and the harness configures it to zero.
/// </summary>
internal sealed class LiveTraffic(LiveTrafficOptions options) : ConvergenceCapability {
  private readonly HashSet<Guid> _live = [];
  private readonly HashSet<Guid> _liveOnlyStreams = [];
  private readonly List<Guid> _ownStreams = [];
  private readonly List<Guid> _consumerStreams = [];
  private readonly List<(int Cycle, long Seal, long Sealable, int Blockers)> _timeline = [];
  private readonly List<string> _written = [];
  private int _n;

  /// <inheritdoc />
  public override string Name => "live-traffic";

  /// <inheritdoc />
  public override int DisturbedCycles => options.Cycles;

  /// <summary>The events delivered live.</summary>
  public IReadOnlyCollection<Guid> Live => _live;

  /// <summary>What it wrote, in order, without the ids a run mints: the stream's kind, the type and the tenant.</summary>
  public IReadOnlyList<string> Written => _written;

  /// <inheritdoc />
  public override Task PrepareAsync(ConvergencePair pair) {
    _ownStreams.AddRange(Enumerable.Range(0, 3).Select(_ => TrackedGuid.New().Value));
    _liveOnlyStreams.UnionWith(_ownStreams);
    _consumerStreams.AddRange(Enumerable.Range(0, 2).Select(_ => TrackedGuid.New().Value));
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public override async Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
    if (cycle <= options.Cycles && step.Name == options.EmitBefore) {
      await _writeAsync(pair, cycle);
    }
    return true;
  }

  /// <inheritdoc />
  public override async Task AfterCycleAsync(ConvergencePair pair, int cycle) {
    if (cycle <= options.Cycles) {
      var census = await ConvergenceCensus.TakeAsync(pair);
      _timeline.Add((cycle, census.Seal, census.SealableHead, census.Blockers.Count(b => b.Kind != BlockerKind.Unexplained)));
    }
  }

  /// <inheritdoc />
  public override Task<CapabilityFinding> JudgeAsync(ConvergencePair pair, PairCensus census) {
    var found = CapabilityFinding.None;
    var requests = pair.Harness.RedeliveryRequests();
    var namedById = requests.SelectMany(r => r.EventIds ?? []).Where(_live.Contains).Distinct().ToList();
    var liveStreamsAsked = requests.SelectMany(r => r.StreamIds ?? []).Where(_liveOnlyStreams.Contains).Distinct().ToList();
    var asked = pair.Harness.PositionAsks().SelectMany(a => a.EventIds).Where(_live.Contains).Distinct().ToList();
    var alongside = pair.Harness.Redelivered.Where(_live.Contains).Distinct().Count();
    Notes.Add($"live traffic: {_live.Count} event(s) delivered live in {options.Cycles} cycle(s), {alongside} of them redelivered "
              + "with a stream asked for another reason; "
              + string.Join("; ", _timeline.Select(t => $"cycle {t.Cycle} seal {t.Seal} of {t.Sealable}, {t.Blockers} blocker(s)")));
    if (namedById.Count > 0 || liveStreamsAsked.Count > 0 || asked.Count > 0) {
      found |= CapabilityFinding.LiveTrafficBecameRepair;
      Notes.Add($"live traffic became repair: {namedById.Count} live event(s) named by a redelivery request, {liveStreamsAsked.Count} "
                + $"stream(s) only live traffic wrote asked to be redelivered, {asked.Count} live event(s) asked for by position (first: "
                + $"{string.Join(", ", namedById.Concat(liveStreamsAsked).Concat(asked).Take(3))})");
    }
    // The first two cycles are the era's own history settling; from the third, a seal short of the head with nothing in the
    // stores to explain it for a whole cycle is the traffic's, when the pair seals once the traffic stops.
    var lagging = LaggingCycles(_timeline);
    if (lagging.Count > 0 && census.Sealed) {
      found |= CapabilityFinding.SealFellBehindTheMovingHead;
      Notes.Add("the seal fell behind the moving head: " + string.Join("; ", lagging.Select(t => $"cycle {t.Cycle} at {t.Seal} of {t.Sealable}")));
    }
    return Task.FromResult(found);
  }

  /// <summary>The cycles whose seal fell behind the moving head: from the third, a seal short of the sealable head when the
  /// census names nothing to explain it, neither after this cycle nor after the one before. A census is taken after its cycle,
  /// so a blocker it no longer names may have cleared after that cycle's audit ran; the seal can move only on the next audit,
  /// and the cycle a blocker clears in is the history settling, not the traffic's lag.</summary>
  internal static IReadOnlyList<(int Cycle, long Seal, long Sealable, int Blockers)> LaggingCycles(
      IReadOnlyList<(int Cycle, long Seal, long Sealable, int Blockers)> timeline) =>
    [.. timeline.Where((t, i) => t.Cycle >= 3 && t.Blockers == 0 && t.Seal < t.Sealable && i > 0 && timeline[i - 1].Blockers == 0)];

  private async Task _writeAsync(ConvergencePair pair, int cycle) {
    var h = pair.Harness;
#pragma warning disable S2245 // a seeded generator is the point: one seed writes one traffic, so a run is reproducible
    var random = new Random((options.Seed * 1000) + cycle);
#pragma warning restore S2245
    var entry = _entryType(pair);
    var existing = await _existingStreamsAsync(pair);
    var emits = new List<TwoServiceEmit>();
    while (emits.Count < options.OriginEventsPerCycle) {
      var tenant = options.Tenants is { Count: > 0 } tenants ? tenants[random.Next(tenants.Count)] : null;
      var roll = random.NextDouble();
      if (roll < options.ExistingStreamShare && existing.Count > 0) {
        emits.Add(entry(existing[random.Next(existing.Count)], _n++) with { Tenant = tenant });
        _written.Add($"existing {tenant}");
      } else if (roll < options.ExistingStreamShare + options.ShortLivedShare && _consumes<ItemStarted>(pair) && _consumes<ItemCompleted>(pair)) {
        var item = TrackedGuid.New().Value;
        _ = _liveOnlyStreams.Add(item);
        emits.Add(ConvergenceEmit.Of(item, new ItemStarted(item, _n++)) with { Tenant = tenant });
        emits.Add(ConvergenceEmit.Of(item, new ItemCompleted(item, _n++)) with { Tenant = tenant });
        _written.Add($"short-lived {tenant}");
      } else {
        var own = random.Next(_ownStreams.Count);
        emits.Add(entry(_ownStreams[own], _n++) with { Tenant = tenant });
        _written.Add($"own {own} {tenant}");
      }
    }
    var ids = await h.EmitAsync([.. emits]);
    foreach (var id in ids) {
      _ = _live.Add(id);
    }
    _ = await h.DeliverInBatchesAsync(ids, withStreamVersion: true);
    if (options.ConsumerEventsPerCycle > 0) {
      _ = await h.EmitOnConsumerAsync([.. Enumerable.Range(0, options.ConsumerEventsPerCycle).Select(k => {
        var stream = _consumerStreams[k % _consumerStreams.Count];
        return ConvergenceEmit.Of(stream, new LocalNoteRecorded(stream, _n++));
      })]);
    }
  }

  /// <summary>The entry the traffic appends, of a type the pair's consumer consumes.</summary>
  private static Func<Guid, int, TwoServiceEmit> _entryType(ConvergencePair pair) {
    if (_consumes<EntryAppended>(pair)) {
      return (s, n) => ConvergenceEmit.Of(s, new EntryAppended(s, n));
    }
    if (_consumes<ItemStarted>(pair)) {
      return (s, n) => ConvergenceEmit.Of(s, new ItemStarted(s, n));
    }
    return (s, n) => ConvergenceEmit.Of(s, new StepRecorded(s, n));
  }

  private static bool _consumes<T>(ConvergencePair pair) =>
    pair.ConsumedTypes.Any(t => ConvergenceCensus.VersionFree(t) == ConvergenceCensus.VersionFree(ConvergenceEmit.TypeOf<T>()));

  /// <summary>
  /// Streams of the origin's history traffic may append to: written by the origin under a consumed type, live on the origin,
  /// never purged there, holding no ephemeral event (the traffic appends Sourced entries), and not archived on the consumer,
  /// in id order.
  /// </summary>
  private static async Task<List<Guid>> _existingStreamsAsync(ConvergencePair pair) {
    var archivedOnConsumer = new HashSet<Guid>();
    await using (var consumer = await IntegrityServiceNode.OpenAsync(pair.Harness.Consumer)) {
      await using var cmd = consumer.CreateCommand();
      cmd.CommandText = "SELECT stream_id FROM wh_stream_lifecycle WHERE state = 'Archived'";
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        _ = archivedOnConsumer.Add(reader.GetGuid(0));
      }
    }
    var streams = new List<Guid>();
    await using var origin = await IntegrityServiceNode.OpenAsync(pair.Harness.Origin);
    await using (var cmd = origin.CreateCommand()) {
      cmd.CommandText = """
        SELECT DISTINCT e.stream_id FROM wh_event_store e
        WHERE e.origin_service_id IS NULL AND e.event_type = ANY(@types)
          AND NOT EXISTS (SELECT 1 FROM wh_stream_purge_markers m WHERE m.stream_id = e.stream_id)
          AND NOT EXISTS (SELECT 1 FROM wh_stream_lifecycle l WHERE l.stream_id = e.stream_id AND l.state <> 'Active')
          -- A stream never holds ephemeral and Sourced events both (WHIZ133): an origin refuses the append, and a consumer
          -- dead-letters a copy of one that reached it, so the traffic writes none.
          AND NOT EXISTS (SELECT 1 FROM wh_event_store x WHERE x.stream_id = e.stream_id AND (COALESCE(x.flags, 0) & 8) <> 0)
        ORDER BY 1
        """;
      cmd.Parameters.AddWithValue("types", pair.ConsumedTypes.ToArray());
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        var stream = reader.GetGuid(0);
        if (!archivedOnConsumer.Contains(stream)) {
          streams.Add(stream);
        }
      }
    }
    return streams;
  }
}

/// <summary>
/// One side runs the release before the integrity convergence round for the whole run (#3010, #2994): the wire carries its
/// messages as it writes and reads them (<see cref="TwoServiceRelease.BeforeTheRound"/>), its instance's heartbeat has no
/// stream order marker, and it runs no stream order gate. What is simulated is the release's interface: the fields it sends
/// and reads, its registry row, and the steps it lacks. What is not: the release's own code for the steps both releases
/// have; the side runs this build's, over the one schema both releases share (the newest functions, under the names and
/// argument lists the earlier release calls, which migration 1203 keeps equal to this build's while rule 1 is in force).
/// </summary>
internal sealed class EarlierReleasePeer(string side) : ConvergenceCapability {
  private readonly Guid _instance = TrackedGuid.New().Value;

  /// <inheritdoc />
  public override string Name => "earlier-" + side;

  /// <inheritdoc />
  public override CapabilityExpectation Expectation => CapabilityExpectation.ConvergesOrStopsNamed;

  /// <summary>
  /// An earlier release may stop at a child placed under its legacy id: as the origin it names no id, and as the consumer
  /// it reads no stream versions, so it never learns that its origin names ids and never asks.
  /// </summary>
  protected override bool AcceptsAStopAt(BlockerKind first) => first != BlockerKind.Unexplained;

  /// <inheritdoc />
  public override async Task PrepareAsync(ConvergencePair pair) {
    if (side == "origin") {
      pair.Harness.OriginRelease = TwoServiceRelease.BeforeTheRound;
    } else {
      pair.Harness.ConsumerRelease = TwoServiceRelease.BeforeTheRound;
    }
    await _beatAsync(pair);
  }

  /// <inheritdoc />
  public override Task BeforeCycleAsync(ConvergencePair pair, int cycle) => _beatAsync(pair);

  /// <inheritdoc />
  public override Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) =>
    Task.FromResult(!(step.EntryPoint == typeof(StreamOrderGateStep) && IsOn(step, side)));

  /// <inheritdoc />
  public override async Task<CapabilityFinding> JudgeAsync(ConvergencePair pair, PairCensus census) {
    var rule2 = await pair.SidesOrderingByOriginStreamVersionAsync();
    Notes.Add($"the {side} ran the release before the round; sides on stream order rule 2: [{string.Join(", ", rule2)}]");
    return rule2.Contains(side) ? CapabilityFinding.GateOpenedBesideAnEarlierRelease : CapabilityFinding.None;
  }

  private async Task _beatAsync(ConvergencePair pair) {
    var store = side == "origin" ? pair.Harness.Origin : pair.Harness.Consumer;
    _ = await pair.Harness.RecordHeartbeatAsync(store, _instance, TwoServiceRelease.BeforeTheRound);
  }
}

/// <summary>
/// A rolling deploy mid-run (#3010, #2994): both sides start on the release before the round. In cycle 3 an instance of this
/// build starts on the origin beside the earlier one, and the two take the origin's work in turn (odd cycles the earlier);
/// in cycle 5 the earlier origin instance stops and an instance of this build starts on the consumer; in cycle 7 the
/// earlier consumer instance stops. While an earlier instance is live on a side, its store must stay on stream order rule 1;
/// once none is, the cycle's gate must latch rule 2. The pair must converge throughout.
/// </summary>
internal sealed class RollingDeploy : ConvergenceCapability {
  private readonly Dictionary<string, (Guid Earlier, Guid Current, int CurrentFrom, int EarlierUntil)> _sides = new() {
    ["origin"] = (TrackedGuid.New().Value, TrackedGuid.New().Value, 3, 5),
    ["consumer"] = (TrackedGuid.New().Value, TrackedGuid.New().Value, 5, 7),
  };

  /// <inheritdoc />
  public override string Name => "rolling-deploy";

  /// <inheritdoc />
  public override int DisturbedCycles => 8;

  /// <summary>Whether a side's store left rule 1 while an earlier instance was live on it, by cycle.</summary>
  private readonly List<string> _openedEarly = [];

  /// <inheritdoc />
  public override async Task BeforeCycleAsync(ConvergencePair pair, int cycle) {
    foreach (var (side, plan) in _sides) {
      var store = _store(pair, side);
      if (cycle == plan.EarlierUntil) {
        await TwoServiceHarness.StopInstanceAsync(store, plan.Earlier);
      }
      var earlierLive = cycle < plan.EarlierUntil;
      var currentLive = cycle >= plan.CurrentFrom;
      var acting = earlierLive && (!currentLive || cycle % 2 == 1) ? TwoServiceRelease.BeforeTheRound : TwoServiceRelease.Current;
      if (side == "origin") {
        pair.Harness.OriginRelease = acting;
      } else {
        pair.Harness.ConsumerRelease = acting;
      }
    }
    await _beatAsync(pair, cycle);
  }

  /// <inheritdoc />
  public override async Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
    if (step.EntryPoint != typeof(StreamOrderGateStep)) {
      return true;
    }
    var side = IsOn(step, "origin") ? "origin" : "consumer";
    var acting = side == "origin" ? pair.Harness.OriginRelease : pair.Harness.ConsumerRelease;
    // Every live instance beats again just before the gate reads the registry, so the liveness rule sees the fleet as it is.
    await _beatAsync(pair, cycle);
    return acting == TwoServiceRelease.Current;
  }

  /// <inheritdoc />
  public override async Task AfterCycleAsync(ConvergencePair pair, int cycle) {
    var rule2 = await pair.SidesOrderingByOriginStreamVersionAsync();
    foreach (var (side, plan) in _sides) {
      if (cycle < plan.EarlierUntil && rule2.Contains(side)) {
        _openedEarly.Add($"cycle {cycle}: the {side}'s store is on rule 2 while its earlier instance is live");
      }
    }
  }

  /// <inheritdoc />
  public override async Task<CapabilityFinding> JudgeAsync(ConvergencePair pair, PairCensus census) {
    var found = CapabilityFinding.None;
    var rule2 = await pair.SidesOrderingByOriginStreamVersionAsync();
    Notes.Add($"rolling deploy: sides on stream order rule 2 at the end: [{string.Join(", ", rule2)}]");
    if (_openedEarly.Count > 0) {
      found |= CapabilityFinding.GateOpenedBesideAnEarlierRelease;
      Notes.AddRange(_openedEarly);
    }
    if (rule2.Count < 2) {
      found |= CapabilityFinding.GateNeverOpened;
    }
    return found;
  }

  private async Task _beatAsync(ConvergencePair pair, int cycle) {
    foreach (var (side, plan) in _sides) {
      var store = _store(pair, side);
      if (cycle < plan.EarlierUntil) {
        _ = await pair.Harness.RecordHeartbeatAsync(store, plan.Earlier, TwoServiceRelease.BeforeTheRound);
      }
      if (cycle >= plan.CurrentFrom) {
        _ = await pair.Harness.RecordHeartbeatAsync(store, plan.Current, TwoServiceRelease.Current);
      }
    }
  }

  private static TwoServiceStore _store(ConvergencePair pair, string side) => side == "origin" ? pair.Harness.Origin : pair.Harness.Consumer;
}

/// <summary>
/// Several tenants on one pair, one of them broken (#3010): after the shape is built, the origin writes a stream under a
/// broken tenant whose middle event the consumer never received and which the origin then purged by its disposition, so no
/// one can redeliver it; past the audit's reach from there (more than <c>MaxAuditWindowsPerAudit</c> windows), it writes a
/// stream under each of two healthy tenants, each missing one event on the consumer, which the origin can redeliver. The
/// healthy tenants must be repaired and the broken one reported; one tenant must not hold the others back. The seal is the
/// origin's, not a tenant's, so the pair stops at the broken tenant's blocker: what is judged is the tenants. Without
/// <c>healthy</c> only the broken tenant is written: the purged event alone. #3051: with <c>oneTenant</c> the broken stream
/// and the healthy ones are all the first healthy tenant's, so a blocker low in a tenant's history holds back a repairable
/// gap of the same tenant; <c>reaches</c> places the healthy streams that many audits' reach above the broken one.
/// </summary>
internal sealed class Tenants(bool healthy = true, bool oneTenant = false, int reaches = 1) : ConvergenceCapability {
  /// <summary>The healthy tenants.</summary>
  public static readonly string[] Healthy = ["tenant-a", "tenant-b"];

  /// <summary>The broken tenant.</summary>
  public const string BROKEN = "tenant-broken";

  private Guid _brokenEvent;
  private long _brokenPosition;

  /// <summary>The broken tenant's stream. Its purged events are known by it: the origin no longer holds their scope.</summary>
  public Guid BrokenStream { get; private set; }

  /// <inheritdoc />
  public override string Name => "tenants";

  /// <inheritdoc />
  public override CapabilityExpectation Expectation => CapabilityExpectation.ConvergesOrStopsNamed;

  /// <inheritdoc />
  public override async Task PrepareAsync(ConvergencePair pair) {
    var h = pair.Harness;
    var width = (long)h.Options.MaxAuditWindowSequences;
    var reach = width * h.Options.MaxAuditWindowsPerAudit;
    TwoServiceEmit entry(Guid s, int n, string tenant) => ConvergenceEmit.Of(s, new EntryAppended(s, n)) with { Tenant = tenant };
    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var n = 0;
    // Fillers of a healthy tenant, written in one batch up to a head.
    async Task fillToAsync(long head) {
      var count = (int)Math.Max(0, head - await EraFixtures.OriginHeadAsync(h));
      if (count > 0) {
        delivered.AddRange(await h.EmitAsync([.. Enumerable.Range(0, count).Select(_ => entry(fillers, n++, Healthy[0]))]));
      }
    }

    BrokenStream = TrackedGuid.New().Value;
    var broken = await h.EmitAsync([.. Enumerable.Range(0, 3).Select(k => entry(BrokenStream, n++, oneTenant ? Healthy[0] : BROKEN))]);
    _brokenEvent = broken[1];
    _brokenPosition = await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @e",
      ("e", _brokenEvent));
    delivered.AddRange([broken[0], broken[2]]);
    await fillToAsync(await EraFixtures.OriginHeadAsync(h) + (reach * reaches) + width);
    var missing = new List<Guid>();
    foreach (var tenant in healthy ? Healthy : []) {
      var stream = TrackedGuid.New().Value;
      var ids = await h.EmitAsync([.. Enumerable.Range(0, 3).Select(k => entry(stream, n++, oneTenant ? Healthy[0] : tenant))]);
      delivered.AddRange([ids[0], ids[2]]);
      missing.Add(ids[1]);
    }
    var head = await EraFixtures.OriginHeadAsync(h);
    await fillToAsync(((head / width) + 2) * width);
    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    await TwoServiceHarness.ExecuteAsync(h.Origin,
      "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'stream-disposition', @r)",
      ("s", new[] { BrokenStream }), ("p", TrackedGuid.New().Value), ("r", EraFixtures.DISPOSITION_PURGE_REASON));
    Notes.Add($"tenants: {BROKEN} stream {BrokenStream} lost event {_brokenEvent} to the origin's purge; healthy tenants each miss one "
              + $"event ({string.Join(", ", missing)}), more than {reach * reaches} positions above it{(oneTenant ? ", all in one tenant" : "")}");
  }

  /// <inheritdoc />
  public override async Task<CapabilityFinding> JudgeAsync(ConvergencePair pair, PairCensus census) {
    var found = CapabilityFinding.None;
    var held = census.Blockers.Concat(census.BelowSeal).Where(b => Healthy.Contains(b.Tenant) && b.StreamId != BrokenStream).ToList();
    var broken = census.Blockers.Concat(census.BelowSeal).Where(b => b.Tenant == BROKEN || b.StreamId == BrokenStream).ToList();
    Notes.Add($"tenants: healthy blockers {held.Count}, broken-tenant blockers {broken.Count} "
              + $"({string.Join(", ", broken.Select(b => b.Kind).Distinct())})");
    if (held.Count > 0) {
      found |= CapabilityFinding.HealthyTenantBlocked;
      Notes.AddRange(held.Take(4).Select(b => $"  healthy tenant {b.Tenant} still blocked: {b.Kind} event {b.EventId} at {b.Position}: {b.Detail}"));
    }
    if (broken.Count > 0 && !await _reportedAsync(pair)) {
      found |= CapabilityFinding.BrokenTenantNotReported;
    }
    return found;
  }

  /// <summary>Whether the engine recorded the broken tenant's stream or event anywhere an operator sees it.</summary>
  private async Task<bool> _reportedAsync(ConvergencePair pair) {
    var ledger = await TwoServiceHarness.CountAsync(pair.Harness.Consumer, """
      SELECT count(*) FROM wh_integrity_ledger
      WHERE stream_id = @s OR (window_from <= @p AND window_until > @p)
      """, ("s", BrokenStream), ("p", _brokenPosition));
    var unknown = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = @e", ("e", _brokenEvent));
    var stream = BrokenStream.ToString();
    var logged = pair.Logs.Entries.Any(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning
      && (e.Message.Contains(stream, StringComparison.Ordinal) || e.Message.Contains(_brokenEvent.ToString(), StringComparison.Ordinal)));
    Notes.Add(string.Create(CultureInfo.InvariantCulture,
      $"tenants: the broken tenant is recorded in {ledger} ledger row(s), {unknown} unknown answer(s), {(logged ? "a" : "no")} warning naming it"));
    return ledger > 0 || unknown > 0 || logged;
  }
}

/// <summary>
/// Separate clocks with skew (#3010): the origin's clock runs <c>skew</c> ahead of the consumer's for the first three cycles,
/// then the same behind it for the rest of the run, so the consumer is first behind and then ahead of its origin. Both
/// exceed a cycle and the settle window. The database's clock is one server's for both stores and is not skewed.
/// </summary>
internal sealed class ClockSkew(TimeSpan skew) : ConvergenceCapability {
  /// <inheritdoc />
  public override string Name => "clock-skew";

  /// <inheritdoc />
  public override int DisturbedCycles => 6;

  /// <inheritdoc />
  public override Task BeforeCycleAsync(ConvergencePair pair, int cycle) {
    pair.OriginClock.Skew = cycle <= 3 ? skew : -skew;
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public override Task<CapabilityFinding> JudgeAsync(ConvergencePair pair, PairCensus census) {
    Notes.Add($"clock skew: the origin ran {skew.TotalDays} day(s) ahead for cycles 1-3, then as far behind");
    return Task.FromResult(CapabilityFinding.None);
  }
}

/// <summary>
/// Restarts and redeploys during audits (#3010): a schedule of restarts of the origin and the consumer, each at the first
/// moment it names on or after its cycle: with the consumer's manifest ask on its way to the origin, with the origin's answer
/// on its way back, with a repair request or a redelivery in flight, with a positions ask or answer in flight, and between two
/// steps of a cycle. The bus is durable: the message is handed to the restarted process. With <c>lose</c> the schedule loses
/// one message of each answer kind instead, as a transport that does not keep it would, and nothing restarts: a lost answer
/// must be asked again. Nothing a side held in memory may be needed to converge.
/// </summary>
internal sealed class Restarts(bool lose) : ConvergenceCapability {
  private const int WINDOW = 8;
  private readonly List<(int From, TwoServiceWireDirection Direction, string Kind, string Side)> _pending = lose
    ? [
      (1, TwoServiceWireDirection.ToConsumer, nameof(Whizbang.Core.Messaging.IntegrityManifest), ""),
      (1, TwoServiceWireDirection.ToOrigin, nameof(Whizbang.Core.Messaging.RequestRedeliveryCommand), ""),
      (1, TwoServiceWireDirection.ToConsumer, "RedeliveryComposite", ""),
      (1, TwoServiceWireDirection.ToConsumer, nameof(Whizbang.Core.Messaging.OriginPositionsAnswer), ""),
      (1, TwoServiceWireDirection.ToConsumer, nameof(Whizbang.Core.Messaging.BackfillWindowAnswer), ""),
    ]
    : [
      // Each at the first message of its kind: repairs and position asks happen in a shape's first cycles, if at all.
      (1, TwoServiceWireDirection.ToOrigin, nameof(Whizbang.Core.Messaging.RequestIntegrityManifest), "origin"),
      (2, TwoServiceWireDirection.ToConsumer, nameof(Whizbang.Core.Messaging.IntegrityManifest), "consumer"),
      (1, TwoServiceWireDirection.ToOrigin, nameof(Whizbang.Core.Messaging.RequestRedeliveryCommand), "origin"),
      (1, TwoServiceWireDirection.ToConsumer, "RedeliveryComposite", "consumer"),
      (1, TwoServiceWireDirection.ToOrigin, nameof(Whizbang.Core.Messaging.RequestOriginPositions), "origin"),
      (1, TwoServiceWireDirection.ToConsumer, nameof(Whizbang.Core.Messaging.OriginPositionsAnswer), "consumer"),
    ];
  private readonly List<string> _fired = [];
  private int _cycle;

  /// <inheritdoc />
  public override string Name => lose ? "lost-in-flight" : "restarts";

  /// <inheritdoc />
  public override int DisturbedCycles => WINDOW;

  /// <inheritdoc />
  public override Task PrepareAsync(ConvergencePair pair) {
    pair.Harness.Interceptor = async hop => {
      if (_cycle > WINDOW) {
        return true;
      }
      var due = _pending.FindIndex(p => p.From <= _cycle && p.Direction == hop.Direction && p.Kind == hop.Kind);
      if (due < 0) {
        return true;
      }
      var (_, _, kind, side) = _pending[due];
      _pending.RemoveAt(due);
      if (lose) {
        _fired.Add($"cycle {_cycle}: lost a {kind}");
        return false;
      }
      await pair.RestartAsync(side);
      _fired.Add($"cycle {_cycle}: the {side} restarted with a {kind} in flight to it");
      return true;
    };
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public override Task BeforeCycleAsync(ConvergencePair pair, int cycle) {
    _cycle = cycle;
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public override async Task AfterStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
    if (lose) {
      return;
    }
    // Between two steps of a cycle: both sides after the consumer's audit in cycle 1, the origin after its checkpoint in 3.
    if (cycle == 1 && step.Name == "consumer: audit") {
      await pair.RestartAsync("origin");
      await pair.RestartAsync("consumer");
      _fired.Add("cycle 1: both sides restarted between the consumer's audit and its repair drain");
    } else if (cycle == 3 && step.Name == "origin: checkpoint") {
      await pair.RestartAsync("origin");
      _fired.Add("cycle 3: the origin restarted after its checkpoint");
    }
  }

  /// <inheritdoc />
  public override Task<CapabilityFinding> JudgeAsync(ConvergencePair pair, PairCensus census) {
    Notes.Add($"{Name}: {_fired.Count} fired: {string.Join("; ", _fired)}");
    if (_pending.Count > 0) {
      Notes.Add($"{Name}: not exercised (nothing of the kind was in flight in cycles 1-{WINDOW}): "
                + string.Join(", ", _pending.Select(p => $"{p.Kind} to the {(p.Direction == TwoServiceWireDirection.ToOrigin ? "origin" : "consumer")}")));
    }
    return Task.FromResult(CapabilityFinding.None);
  }
}
