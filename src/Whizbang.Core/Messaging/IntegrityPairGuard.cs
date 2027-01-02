// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;
using Whizbang.Rules;

namespace Whizbang.Core.Messaging;

/// <summary>Which end of a service pair this service is for one integrity message (#2362).</summary>
/// <docs>resilience/stream-integrity#the-pair-guard</docs>
public enum IntegrityPairSide {
  /// <summary>This service is the origin: it answers the peer's manifest or redelivery requests.</summary>
  Origin = 0,

  /// <summary>This service is the consumer: it compares the peer's manifests and checkpoints.</summary>
  Consumer = 1,
}

/// <summary>One service pair's guard state, as the guard last saw it (#2362).</summary>
/// <param name="Peer">The other service's name.</param>
/// <param name="Side">Which end this service is.</param>
/// <param name="Verdict">The last comparison.</param>
/// <param name="HaltedSince">When the pair was first seen halted, or null while it agrees.</param>
/// <param name="Alerted">True once the halt passed <see cref="IntegrityPairGuardOptions.HaltedAlertAfter"/> and was alerted.</param>
/// <docs>resilience/stream-integrity#the-pair-guard</docs>
public sealed record IntegrityPairState(
  string Peer, IntegrityPairSide Side, RulePairVerdict Verdict, DateTimeOffset? HaltedSince, bool Alerted) {
  /// <summary>
  /// #2615: when the peer's last message was admitted, or null for a halt loaded from the store and not seen since. A
  /// checkpoint is stamped at the oldest version negotiated with a consumer seen within
  /// <see cref="IntegrityPairGuardOptions.BroadcastVersionLookback"/>.
  /// </summary>
  public DateTimeOffset? LastSeen { get; init; }

  /// <summary>#2615: the versions the peer advertised in its last message, or null when it carried no rules.</summary>
  public RuleVersionSupport? PeerSupport { get; init; }
}

/// <summary>
/// One pair's halt as the store keeps it (#2377): who and which end, why, both sides' rule versions and fingerprints,
/// when it began and when it was alerted. A service keeps one open halt per peer and side.
/// </summary>
/// <param name="Peer">The other service's name.</param>
/// <param name="Side">Which end this service is.</param>
/// <param name="Reason">Why the pair is halted.</param>
/// <param name="DifferingTypes">The shared types whose rules differ; empty unless the reason is the types' rules.</param>
/// <param name="LocalSemanticsVersion">This service's rule-semantics version.</param>
/// <param name="LocalEligibilitySqlVersion">This service's eligibility SQL version.</param>
/// <param name="LocalFingerprint">This service's rule fingerprint over the types the pair shares.</param>
/// <param name="PeerSemanticsVersion">The peer's rule-semantics version; null when it sent no fingerprint.</param>
/// <param name="PeerEligibilitySqlVersion">The peer's eligibility SQL version; null when it sent no fingerprint.</param>
/// <param name="PeerFingerprint">The peer's fingerprint; null when it sent none.</param>
/// <param name="HaltedAt">When the pair was first seen halted.</param>
/// <param name="AlertedAt">When the halt was alerted, or null while it has not been.</param>
/// <docs>resilience/stream-integrity#the-pair-guard</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A positional record of the columns one halt keeps: both sides' versions and fingerprints are separate fields an operator reads.")]
public sealed record IntegrityPairHaltRecord(
  string Peer, IntegrityPairSide Side, RulePairHaltReason Reason, IReadOnlyList<string> DifferingTypes,
  int LocalSemanticsVersion, int LocalEligibilitySqlVersion, string LocalFingerprint,
  int? PeerSemanticsVersion, int? PeerEligibilitySqlVersion, string? PeerFingerprint,
  DateTimeOffset HaltedAt, DateTimeOffset? AlertedAt) {
  /// <summary>#2615: the versions the peer supports, as its message said (exactly its stamped version from a release
  /// before #2615); null when it sent no fingerprint.</summary>
  public RuleVersionSupport? PeerSupport { get; init; }
}

/// <summary>
/// The pair guard (#2362): integrity runs for a service pair only while both apply the same eligibility rules to the
/// event types they share. Every integrity receptor asks it before comparing, repairing or redelivering; on a mismatch
/// the pair is halted, with an error naming both sides' versions and the types that differ, a halted-pair metric, and an
/// alert once it stays halted past <see cref="IntegrityPairGuardOptions.HaltedAlertAfter"/>. The pair resumes on its own
/// with the first message whose rules match.
/// </summary>
/// <remarks>
/// <para>
/// A peer that sends no fingerprint runs a release that predates it and may compute digests another way, so it is a
/// mismatch: a rolling deploy halts a mixed pair instead of repairing losses that are not real.
/// </para>
/// <para>
/// #2377: a halt survives a restart. <see cref="AdmitAsync"/> writes a halt, its alert and its resumption to the store as
/// they happen, and a new process loads the open halts once before its first verdict, so the halted-at time (and with it
/// the alert clock) carries on where it was and the history of stops and resumes is kept. The store keeps history; it
/// never decides a verdict, so a store that cannot be read or written is logged and the guard goes on in memory.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#the-pair-guard</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityPairGuardTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServicePairGuardTests.cs</tests>
public sealed partial class IntegrityPairGuard {
  /// <summary>The <c>state</c> attribute of a pair that agrees.</summary>
  public const string STATE_AGREED = "agreed";

  /// <summary>The <c>state</c> attribute of a halted pair.</summary>
  public const string STATE_HALTED = "halted";

  /// <summary>
  /// The <c>state</c> attribute of a pair paused because its two services run different rules versions (#2588): an
  /// expected state between services that deploy separately, until both upgrade.
  /// </summary>
  public const string STATE_PAUSED = "paused";

  /// <summary>
  /// Whether a halt reason is a rules-version pause (#2588): the two services share no rules version, so one of them
  /// must upgrade (#2615, owner decision N5). The reasons recorded before #2615, a different semantics or SQL version,
  /// read as pauses too.
  /// </summary>
  /// <param name="reason">The reason.</param>
  /// <returns>True for a rules-version difference.</returns>
  public static bool IsRulesVersionPause(RulePairHaltReason reason) =>
    reason is RulePairHaltReason.SemanticsVersion or RulePairHaltReason.EligibilitySqlVersion or RulePairHaltReason.NoSharedVersion;

  private readonly ConcurrentDictionary<(string Peer, IntegrityPairSide Side), IntegrityPairState> _pairs = new();
  private readonly IRuleFingerprintSource _rules;
  private readonly IntegrityPairGuardOptions _options;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly Counter<long>? _halts;
  private readonly Counter<long>? _alerts;
  private readonly Counter<long>? _pauses;
  private readonly Counter<long>? _pauseAlerts;
  private readonly Counter<long>? _versionChanges;
  private readonly Lock _hydrateLock = new();
  private bool _hydrated;
  private Task? _hydrating;

  /// <summary>A guard over this service's rules.</summary>
  /// <param name="rules">This service's rules.</param>
  /// <param name="options">The integrity options; the guard reads <see cref="StreamIntegrityOptions.PairGuard"/>.</param>
  /// <param name="logger">Where halts, alerts and resumptions are logged.</param>
  /// <param name="time">The clock the halt age is measured on; null for the system clock.</param>
  /// <param name="metrics">The metrics root, or null for none.</param>
  public IntegrityPairGuard(
      IRuleFingerprintSource rules, IOptions<StreamIntegrityOptions> options, ILogger<IntegrityPairGuard> logger,
      TimeProvider? time = null, WhizbangMetrics? metrics = null) {
    _rules = ArgumentGuard.NotNull(rules);
    _options = (options?.Value ?? throw new ArgumentNullException(nameof(options))).PairGuard;
    _logger = ArgumentGuard.NotNull(logger);
    _time = time ?? TimeProvider.System;
    if (metrics is not null) {
      var meter = metrics.MeterFactory.Create(StreamIntegrityMetrics.METER_NAME);
      _halts = meter.CreateCounter<long>("whizbang.stream_integrity.pair_halts",
        description: "Service pairs halted because their eligibility rules differ; tagged by reason and side");
      _alerts = meter.CreateCounter<long>("whizbang.stream_integrity.pair_halt_alerts",
        description: "Halted service pairs that stayed halted past PairGuard:HaltedAlertAfter; tagged by side");
      // #2588: a pair whose services run different rules versions is paused, not halted: expected until both upgrade.
      _pauses = meter.CreateCounter<long>("whizbang.stream_integrity.pair_rules_version_pauses",
        description: "Service pairs paused because their services run different rules versions, expected until both upgrade; tagged by side");
      _pauseAlerts = meter.CreateCounter<long>("whizbang.stream_integrity.pair_rules_version_pause_alerts",
        description: "Paused service pairs still on different rules versions past PairGuard:HaltedAlertAfter; tagged by side");
      _ = meter.CreateObservableGauge("whizbang.stream_integrity.pair_state", _stateMeasurements,
        description: "1 for each service pair in its current state (agreed | halted | paused), by peer and side");
      _ = meter.CreateObservableGauge("whizbang.stream_integrity.pair_halted_seconds", _haltedSecondsMeasurements, unit: "s",
        description: "How long each halted service pair has been halted, by peer and side");
      // #2615: the version each pair compares under, and every change of it.
      _versionChanges = meter.CreateCounter<long>("whizbang.stream_integrity.pair_rules_version_changes",
        description: "Changes of the rules version a service pair compares under; tagged by side and direction (down | up)");
      _ = meter.CreateObservableGauge("whizbang.stream_integrity.pair_rules_version", _versionMeasurements,
        description: "The rules version each service pair compares under, by peer, side and axis (semantics | eligibility_sql)");
      _ = meter.CreateObservableGauge("whizbang.stream_integrity.rule_fingerprint_info",
        () => new Measurement<long>(1, new KeyValuePair<string, object?>("fingerprint", ServiceFingerprint)),
        description: "Info gauge: this service's rule fingerprint over every event type it knows");
    }
  }

  /// <summary>
  /// The guard a receptor falls back to when none is registered: it knows no type (so it compares versions only),
  /// keeps state per process and logs nothing. Integrity is never unguarded.
  /// </summary>
  public static IntegrityPairGuard Fallback { get; } = new(
    CatalogRuleFingerprintSource.Empty, Options.Create(new StreamIntegrityOptions()), NullLogger<IntegrityPairGuard>.Instance);

  /// <summary>The registered guard, or <see cref="Fallback"/>.</summary>
  /// <param name="services">The scope's services.</param>
  /// <returns>The guard.</returns>
  public static IntegrityPairGuard Resolve(IServiceProvider services) =>
    ArgumentGuard.NotNull(services).GetService<IntegrityPairGuard>() ?? Fallback;

  /// <summary>This service's rule fingerprint over every event type it knows.</summary>
  public string ServiceFingerprint => _rules.RulesFor(null).Fingerprint();

  /// <summary>
  /// This service's rules for <paramref name="eventTypes"/>, as a message to one peer carries them (#2615): stamped under
  /// the version last negotiated with that peer, or this service's newest before any, with the versions this service
  /// supports and its hashes in every other supported form. A peer on a release before #2615 reads the stamped version
  /// only, so a message to it matches once its version is known.
  /// </summary>
  /// <param name="peer">The service the message goes to.</param>
  /// <param name="side">Which end of the pair this service is.</param>
  /// <param name="eventTypes">The types the message is about; null for every type this service knows.</param>
  /// <returns>The fingerprint to stamp.</returns>
  public RuleFingerprint StampFor(string peer, IntegrityPairSide side, IEnumerable<string>? eventTypes) {
    ArgumentNullException.ThrowIfNull(peer);
    var version = _pairs.TryGetValue((peer, side), out var pair) && pair.Verdict.Negotiated is { } negotiated
      ? negotiated
      : _rules.Supported.Max;
    return _stamp(version, eventTypes);
  }

  /// <summary>
  /// This service's rules for <paramref name="eventTypes"/>, as a message every consumer reads carries them (an
  /// integrity checkpoint, #2615 owner decision N3): stamped under the oldest version negotiated with a consumer seen
  /// within <see cref="IntegrityPairGuardOptions.BroadcastVersionLookback"/>, axis by axis, or this service's floor
  /// before any. A consumer on a release before #2615 reads the stamped version only; every later one negotiates from
  /// the range and forms.
  /// </summary>
  /// <param name="eventTypes">The types the message is about; null for every type this service knows.</param>
  /// <returns>The fingerprint to stamp.</returns>
  public RuleFingerprint StampBroadcast(IEnumerable<string>? eventTypes) {
    var since = _time.GetUtcNow() - _options.BroadcastVersionLookback;
    var versions = _pairs.Values
      .Where(p => p.Side == IntegrityPairSide.Origin && p.LastSeen >= since && p.Verdict.Negotiated is not null)
      .Select(p => p.Verdict.Negotiated!.Value)
      .ToList();
    var version = versions.Count == 0
      ? _rules.Supported.Min
      : new RuleVersion(versions.Min(v => v.Semantics), versions.Min(v => v.EligibilitySql));
    return _stamp(version, eventTypes);
  }

  private RuleFingerprint _stamp(RuleVersion version, IEnumerable<string>? eventTypes) {
    var types = eventTypes?.ToList();
    var supported = _rules.Supported;
    var primary = _rules.RulesFor(types, version.Semantics);
    var others = Enumerable.Range(supported.Semantics.Min, supported.Semantics.Max - supported.Semantics.Min + 1)
      .Where(v => v != version.Semantics)
      .Select(v => _rules.RulesFor(types, v));
    return RuleFingerprint.From(new RuleSet(version.Semantics, version.EligibilitySql, primary.TypeHashes), supported, others);
  }

  /// <summary>The pairs seen so far, as last seen.</summary>
  public IReadOnlyList<IntegrityPairState> GetPairs() => [.. _pairs.Values];

  /// <summary>
  /// Compares a peer's rules with this service's over the types they share, records the pair's state and reports a
  /// change: an error when it halts (or halts for another reason), a warning when it stays halted past the alert
  /// threshold, and an information line when it resumes. #2377: with a <paramref name="store"/>, the open halts it kept
  /// are loaded first (once per process), and a halt, its alert and its resumption are written to it as they happen.
  /// </summary>
  /// <param name="store">The service's store; null keeps the state in memory only.</param>
  /// <param name="peer">The other service's name.</param>
  /// <param name="side">Which end this service is.</param>
  /// <param name="peerRules">The fingerprint the peer's message carried, or null when it carried none.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The verdict: integrity runs for the message only when it agrees.</returns>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityPairGuardDurabilityTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServicePairGuardTests.cs:ARestartDuringAHalt_KeepsTheHaltedAt_TheAlertFiresOnSchedule_AndTheResumptionIsKeptAsync</tests>
  public async Task<RulePairVerdict> AdmitAsync(
      IWorkCoordinator? store, string peer, IntegrityPairSide side, RuleFingerprint? peerRules,
      CancellationToken cancellationToken = default) {
    if (store is null) {
      return Admit(peer, side, peerRules);
    }
    await _ensureHydratedAsync(store, cancellationToken).ConfigureAwait(false);
    var verdict = _admit(peer, side, peerRules, out var change);
    await _keepAsync(store, change, cancellationToken).ConfigureAwait(false);
    return verdict;
  }

  /// <summary>
  /// #3497: whether the pair stands halted or paused, by its last verdict (or the halt the store kept across a restart).
  /// For work no message of the peer starts, such as the recheck of pending gaps: it compares nothing and changes nothing.
  /// A pair no verdict is known for is not halted.
  /// </summary>
  /// <param name="store">Where halts are kept.</param>
  /// <param name="peer">The other service's name.</param>
  /// <param name="side">Which end this service is.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True while the pair is halted or paused.</returns>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityPairGuardTests.cs:IsHalted_IsTheLastVerdictOfThatSide_AndFalseForAnUnknownPairAsync</tests>
  public async Task<bool> IsHaltedAsync(
      IWorkCoordinator store, string peer, IntegrityPairSide side, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(peer);
    await _ensureHydratedAsync(store, cancellationToken).ConfigureAwait(false);
    return _pairs.TryGetValue((peer, side), out var pair) && pair.HaltedSince is not null;
  }

  /// <summary>
  /// The verdict, with the pair's state kept in memory only (<see cref="AdmitAsync"/> without a store).
  /// </summary>
  /// <param name="peer">The other service's name.</param>
  /// <param name="side">Which end this service is.</param>
  /// <param name="peerRules">The fingerprint the peer's message carried, or null when it carried none.</param>
  /// <returns>The verdict.</returns>
  internal RulePairVerdict Admit(string peer, IntegrityPairSide side, RuleFingerprint? peerRules) =>
    _admit(peer, side, peerRules, out _);

  /// <summary>What one verdict changed, for the store (#2377).</summary>
  private readonly record struct PairChange(
    IntegrityPairHaltRecord? Halted, (string Peer, IntegrityPairSide Side, DateTimeOffset At)? Alerted,
    (string Peer, IntegrityPairSide Side, DateTimeOffset At)? Resumed);

  private RulePairVerdict _admit(string peer, IntegrityPairSide side, RuleFingerprint? peerRules, out PairChange change) {
    ArgumentNullException.ThrowIfNull(peer);
    change = default;
    // #2615: negotiate the highest version both support, then compare the shared types in that version's form.
    var stamp = peerRules?.ToStamp();
    var theirTypes = stamp?.Primary.TypeHashes.Keys.ToList() ?? [];
    var supported = _rules.Supported;
    var verdict = RuleNegotiation.Negotiate(supported, version => _rules.RulesFor(theirTypes, version), stamp);
    var mine = _rules.RulesFor(theirTypes, supported.Semantics.Max);
    var peerSupport = stamp?.EffectiveSupport;
    var now = _time.GetUtcNow();
    var key = (peer, side);
    var previous = _pairs.TryGetValue(key, out var known) ? known : null;
    _noteVersionChange(peer, side, previous?.Verdict.Negotiated ?? supported.Max, verdict.Negotiated, peerSupport);
    if (verdict.IsAgreed) {
      _pairs[key] = new IntegrityPairState(peer, side, verdict, null, false) { LastSeen = now, PeerSupport = peerSupport };
      if (previous?.HaltedSince is { } since) {
        var resumedAfter = now - since;
        LogPairResumed(_logger, peer, side, resumedAfter);
        change = new PairChange(null, null, (peer, side, now));
      }
      return verdict;
    }

    var sameHalt = previous is { HaltedSince: not null } && previous.Verdict.Reason == verdict.Reason
      && previous.Verdict.DifferingTypes.SequenceEqual(verdict.DifferingTypes, StringComparer.Ordinal);
    var haltedSince = previous?.HaltedSince ?? now;
    var alerted = previous?.Alerted ?? false;
    var reason = ReasonTag(verdict.Reason);
    var sideTag = _sideTag(side);
    IntegrityPairHaltRecord? halted = null;
    var paused = IsRulesVersionPause(verdict.Reason);
    if (!sameHalt) {
      halted = _reportHalt(peer, side, verdict, mine, stamp, peerRules?.Fingerprint, haltedSince);
    }
    var haltedFor = now - haltedSince;
    (string, IntegrityPairSide, DateTimeOffset)? alertedNow = null;
    if (!alerted && haltedFor >= _options.HaltedAlertAfter) {
      alerted = true;
      alertedNow = (peer, side, now);
      if (paused) {
        _pauseAlerts?.Add(1, new KeyValuePair<string, object?>("side", sideTag));
        LogPairStillPaused(_logger, peer, side, haltedFor, _options.HaltedAlertAfter);
      } else {
        _alerts?.Add(1, new KeyValuePair<string, object?>("side", sideTag));
        LogPairHaltAlert(_logger, peer, side, reason, haltedFor, _options.HaltedAlertAfter);
      }
    }
    _pairs[key] = new IntegrityPairState(peer, side, verdict, haltedSince, alerted) { LastSeen = now, PeerSupport = peerSupport };
    change = new PairChange(halted, alertedNow, null);
    return verdict;
  }

  // A new halt, or one for another reason: a pause (no shared version) is a Warning, any other halt an Error; both
  // counted, and the halt as the store keeps it.
  private IntegrityPairHaltRecord _reportHalt(string peer, IntegrityPairSide side, RulePairVerdict verdict, RuleSet mine,
      RuleStamp? stamp, string? peerFingerprint, DateTimeOffset haltedSince) {
    var reason = ReasonTag(verdict.Reason);
    var sideTag = _sideTag(side);
    var localFingerprint = mine.Fingerprint();
    var theirs = stamp?.Primary;
    var peerSupport = stamp?.EffectiveSupport;
    if (IsRulesVersionPause(verdict.Reason)) {
      // #2588, #2615: two services that share no rules version; expected until one upgrades, so a Warning, not an Error.
      _pauses?.Add(1, new KeyValuePair<string, object?>("side", sideTag));
      var supported = _rules.Supported;
      LogPairPaused(_logger, peer, side, reason, supported, peerSupport!,
        peerSupport!.Semantics.Max < supported.Semantics.Min || peerSupport.EligibilitySql.Max < supported.EligibilitySql.Min
          ? "the peer must upgrade"
          : "this service must upgrade");
    } else {
      _halts?.Add(1, new KeyValuePair<string, object?>("reason", reason), new KeyValuePair<string, object?>("side", sideTag));
      LogPairHalted(_logger, peer, side, reason, mine.SemanticsVersion, mine.EligibilitySqlVersion, localFingerprint,
        theirs?.SemanticsVersion, theirs?.EligibilitySqlVersion, peerFingerprint, string.Join(", ", verdict.DifferingTypes));
    }
    return new IntegrityPairHaltRecord(peer, side, verdict.Reason, verdict.DifferingTypes,
      mine.SemanticsVersion, mine.EligibilitySqlVersion, localFingerprint,
      theirs?.SemanticsVersion, theirs?.EligibilitySqlVersion, peerFingerprint, haltedSince, null) {
      PeerSupport = peerSupport,
    };
  }

  // #2615: a pair's negotiated version changed (or a first contact is below this service's newest): one Information line
  // and one count per change, never per message. A pair with no shared version has nothing to compare under, and is
  // reported by its pause instead.
  private void _noteVersionChange(
      string peer, IntegrityPairSide side, RuleVersion before, RuleVersion? after, RuleVersionSupport? peerSupport) {
    if (after is not { } now || now == before) {
      return;
    }
    var down = now.Semantics < before.Semantics
      || (now.Semantics == before.Semantics && now.EligibilitySql < before.EligibilitySql);
    _versionChanges?.Add(1, new KeyValuePair<string, object?>("side", _sideTag(side)),
      new KeyValuePair<string, object?>("direction", down ? "down" : "up"));
    LogPairVersionChanged(_logger, peer, side, now.Semantics, now.EligibilitySql, _rules.Supported, peerSupport!);
  }

  // #2377: loads the open halts the store kept, once per process, before the first verdict. What this process already
  // learned wins over the kept copy. A load that fails is logged and leaves the guard unloaded, so the next verdict tries
  // again; the store keeps history and never decides a verdict. A canceled load is a stopping host and propagates.
  private async Task _ensureHydratedAsync(IWorkCoordinator store, CancellationToken cancellationToken) {
    Task loading;
    lock (_hydrateLock) {
      if (_hydrated) {
        return;
      }
      loading = _hydrating ??= _loadAsync(store, cancellationToken);
    }
    try {
      await loading.ConfigureAwait(false);
    } catch (OperationCanceledException) {
      _unload();
      throw;
    } catch (Exception ex) {
      _unload();
      LogPairHaltsNotLoaded(_logger, ex);
    }
  }

  private void _unload() {
    lock (_hydrateLock) {
      _hydrating = null;
    }
  }

  private async Task _loadAsync(IWorkCoordinator store, CancellationToken cancellationToken) {
    foreach (var halt in await store.IntegrityLoadPairHaltsAsync(cancellationToken).ConfigureAwait(false) ?? []) {
      _pairs.TryAdd((halt.Peer, halt.Side), new IntegrityPairState(halt.Peer, halt.Side,
        new RulePairVerdict(halt.Reason, halt.DifferingTypes), halt.HaltedAt, halt.AlertedAt is not null));
    }
    lock (_hydrateLock) {
      _hydrated = true;
    }
  }

  // #2377: writes what the verdict changed. A halt comes back as the store keeps it: another instance of this service may
  // have halted the pair earlier, or alerted it, and one service has one halt, so the earlier time and the alert are
  // taken up. A failed write is logged; the verdict stands.
  private async Task _keepAsync(IWorkCoordinator store, PairChange change, CancellationToken cancellationToken) {
    try {
      if (change.Halted is { } halt && await store.IntegrityRecordPairHaltAsync(halt, cancellationToken).ConfigureAwait(false) is { } kept) {
        _takeUp(kept);
      }
      if (change.Alerted is { } alert) {
        await store.IntegrityRecordPairHaltAlertAsync(alert.Peer, alert.Side, alert.At, cancellationToken).ConfigureAwait(false);
      }
      if (change.Resumed is { } resumed) {
        await store.IntegrityRecordPairResumedAsync(resumed.Peer, resumed.Side, resumed.At, cancellationToken).ConfigureAwait(false);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogPairStateNotKept(_logger, ex);
    }
  }

  private void _takeUp(IntegrityPairHaltRecord kept) {
    var key = (kept.Peer, kept.Side);
    if (_pairs.TryGetValue(key, out var current) && current.HaltedSince is { } since) {
      _pairs[key] = current with {
        HaltedSince = kept.HaltedAt < since ? kept.HaltedAt : since,
        Alerted = current.Alerted || kept.AlertedAt is not null,
      };
    }
  }

  /// <summary>The <c>reason</c> attribute of a halt.</summary>
  /// <param name="reason">The reason.</param>
  /// <returns>Its snake_case name.</returns>
  public static string ReasonTag(RulePairHaltReason reason) => reason switch {
    RulePairHaltReason.NoFingerprint => "no_fingerprint",
    RulePairHaltReason.SemanticsVersion => "semantics_version",
    RulePairHaltReason.EligibilitySqlVersion => "eligibility_sql_version",
    RulePairHaltReason.TypeRules => "type_rules",
    RulePairHaltReason.NoSharedVersion => "no_shared_version",
    _ => "none",
  };

  private static string _sideTag(IntegrityPairSide side) => side == IntegrityPairSide.Origin ? "origin" : "consumer";

  private IEnumerable<Measurement<long>> _stateMeasurements() =>
    _pairs.Values.Select(p => new Measurement<long>(1,
      new KeyValuePair<string, object?>("peer", p.Peer),
      new KeyValuePair<string, object?>("side", _sideTag(p.Side)),
      new KeyValuePair<string, object?>("state", _stateTag(p))));

  private static string _stateTag(IntegrityPairState pair) {
    if (pair.HaltedSince is null) {
      return STATE_AGREED;
    }
    return IsRulesVersionPause(pair.Verdict.Reason) ? STATE_PAUSED : STATE_HALTED;
  }

  private IEnumerable<Measurement<long>> _versionMeasurements() =>
    _pairs.Values.Where(p => p.Verdict.Negotiated is not null).SelectMany(p => new[] {
      new Measurement<long>(p.Verdict.Negotiated!.Value.Semantics,
        new KeyValuePair<string, object?>("peer", p.Peer), new KeyValuePair<string, object?>("side", _sideTag(p.Side)),
        new KeyValuePair<string, object?>("axis", "semantics")),
      new Measurement<long>(p.Verdict.Negotiated.Value.EligibilitySql,
        new KeyValuePair<string, object?>("peer", p.Peer), new KeyValuePair<string, object?>("side", _sideTag(p.Side)),
        new KeyValuePair<string, object?>("axis", "eligibility_sql")),
    });

  private IEnumerable<Measurement<double>> _haltedSecondsMeasurements() {
    var now = _time.GetUtcNow();
    return _pairs.Values.Where(p => p.HaltedSince is not null).Select(p => new Measurement<double>(
      (now - p.HaltedSince!.Value).TotalSeconds,
      new KeyValuePair<string, object?>("peer", p.Peer),
      new KeyValuePair<string, object?>("side", _sideTag(p.Side))));
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Error,
    Message = "Integrity halted for the pair with '{Peer}' (this service is the {Side}): {Reason}. This service runs rule "
            + "semantics {LocalSemantics}, eligibility SQL {LocalSql}, fingerprint {LocalFingerprint}; the peer runs "
            + "{PeerSemantics}, {PeerSql}, {PeerFingerprint}. Types whose rules differ: [{DifferingTypes}]. Nothing is "
            + "compared, repaired or redelivered for the pair until its rules match; it resumes on its own")]
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source-generated method: the parameters are the structured log template's placeholders, both sides' versions and fingerprints, and grouping them would lose them as separate structured fields.")]
  static partial void LogPairHalted(ILogger logger, string peer, IntegrityPairSide side, string reason,
    int localSemantics, int localSql, string localFingerprint, int? peerSemantics, int? peerSql, string? peerFingerprint,
    string differingTypes);

  [LoggerMessage(EventId = 2, Level = LogLevel.Critical,
    Message = "Integrity for the pair with '{Peer}' (this service is the {Side}) has been halted for {HaltedFor} ({Reason}), "
            + "past the alert threshold of {Threshold}: a rollout that should have finished, or two services built from "
            + "different rules. Align their releases or their declared rules")]
  static partial void LogPairHaltAlert(ILogger logger, string peer, IntegrityPairSide side, string reason,
    TimeSpan haltedFor, TimeSpan threshold);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Integrity resumed for the pair with '{Peer}' (this service is the {Side}) after {HaltedFor}: the rules match")]
  static partial void LogPairResumed(ILogger logger, string peer, IntegrityPairSide side, TimeSpan haltedFor);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Integrity paused for the pair with '{Peer}' (this service is the {Side}): the two services share no rules "
            + "version ({Reason}). This service supports {LocalSupport}; the peer supports {PeerSupport}, so {WhoUpgrades}. "
            + "Nothing is compared, repaired or redelivered for the pair until they share a version, and it resumes on its own")]
  static partial void LogPairPaused(ILogger logger, string peer, IntegrityPairSide side, string reason,
    RuleVersionSupport localSupport, RuleVersionSupport peerSupport, string whoUpgrades);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "Integrity for the pair with '{Peer}' (this service is the {Side}) now compares under rule semantics "
            + "{Semantics}, eligibility SQL {Sql}: the highest version both support. This service supports {LocalSupport}; "
            + "the peer supports {PeerSupport}")]
  static partial void LogPairVersionChanged(ILogger logger, string peer, IntegrityPairSide side, int semantics, int sql,
    RuleVersionSupport localSupport, RuleVersionSupport peerSupport);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Integrity for the pair with '{Peer}' (this service is the {Side}) is still paused after {PausedFor}, past "
            + "{Threshold}: the two services still run different rules versions. It resumes once the other service upgrades")]
  static partial void LogPairStillPaused(ILogger logger, string peer, IntegrityPairSide side, TimeSpan pausedFor, TimeSpan threshold);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "The pair guard could not load the halts kept before this process started; verdicts go on, and a halt that "
            + "began before the restart is timed from when it is next seen until the load succeeds")]
  static partial void LogPairHaltsNotLoaded(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "The pair guard could not keep a pair's halt, alert or resumption in the store; the verdict stands, and the "
            + "halt history misses this change")]
  static partial void LogPairStateNotKept(ILogger logger, Exception exception);
}
