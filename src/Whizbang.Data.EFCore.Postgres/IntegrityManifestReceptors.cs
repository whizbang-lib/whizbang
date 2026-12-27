// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Stream-integrity Phase A, ORIGIN side — answers a received
/// <see cref="RequestIntegrityManifest"/> with this service's identity digests, published
/// wire-only as <see cref="IntegrityManifest"/> chunks TARGETED back at the requester. A1c: the
/// answer honors the requested <see cref="ManifestLevel"/> and source — table-driven by default
/// (<see cref="IWorkCoordinator.GetStreamDigestsAsync"/> /
/// <see cref="IWorkCoordinator.GetTypeDigestsAsync"/>, O(buckets)); a sweep request
/// (<see cref="RequestIntegrityManifest.UseRecompute"/>) or a provider without the digest table
/// falls back to the full recompute. An origin with no matching history stays silent —
/// comparison is per-bucket, so absence means nothing to audit, and a lost chunk's buckets
/// simply re-audit next cycle.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs</tests>
/// <summary>
/// Metric dimension names shared by the manifest receptors in this file. Only the ones that
/// recur are named here; a dimension used once reads better spelled at its use.
/// </summary>
internal static class IntegrityManifestTags {
  /// <summary>Names the service a manifest message came from.</summary>
  internal const string ORIGIN = "origin";

  /// <summary>Why a deficit bucket was deferred instead of added to the paced repair drain.</summary>
  internal const string DEFERRAL_REASON = "reason";
}

/// <summary>
/// The decisions every integrity receptor makes the same way before it asks an origin to redeliver:
/// which repair ledger bounds the asking, which topic the redelivery is sent back to, and which
/// commit-sequence window the request covers. Taken once here so the checkpoint and manifest
/// receptors cannot drift apart on any of them.
/// </summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairSupportTests.cs</tests>
internal static class IntegrityRepairSupport {
  /// <summary>
  /// The repair ledger: the registered <see cref="IIntegrityRepairLedger"/> (the coordinator-backed,
  /// fleet-wide one) when a host has one, else the registered in-process
  /// <see cref="IntegrityRepairLedger"/>, else a fresh in-process ledger so an unwired host still
  /// gets bounded asking rather than none.
  /// </summary>
  /// <param name="services">The scope the receptor resolves from.</param>
  /// <returns>The ledger to consult.</returns>
  internal static IIntegrityRepairLedger ResolveLedger(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return services.GetService<IIntegrityRepairLedger>()
      ?? (IIntegrityRepairLedger?)services.GetService<IntegrityRepairLedger>()
      ?? new IntegrityRepairLedger();
  }

  /// <summary>
  /// The topic a redelivery is sent back to: the configured <see cref="StreamIntegrityOptions.RepairTopic"/>, else this
  /// service's own command inbox, else its first consumer destination (#2078), else null, which the callers read as
  /// "no return address, skip the request".
  /// </summary>
  /// <param name="options">The stream-integrity options.</param>
  /// <param name="services">The scope the receptor resolves from.</param>
  /// <returns>The reply topic, or null when the service has none.</returns>
  internal static string? ResolveRepairTopic(StreamIntegrityOptions options, IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(services);
    if (options.RepairTopic is not null) {
      return options.RepairTopic;
    }
    // #2078: the one rule every integrity component uses: this service's own command inbox when it has one.
    return Whizbang.Core.Workers.RepairTopicResolver.Resolve(options.RepairTopic, services);
  }

  /// <summary>
  /// Maps a manifest's compared window <c>[since, until)</c> onto a redelivery command's
  /// exclusive-floor / inclusive-ceiling pair (#80-C range-bounded backfill). A manifest without a
  /// window, or one starting at the beginning, leaves that side null: the whole-history semantics.
  /// </summary>
  /// <param name="manifest">The manifest whose window disagreed.</param>
  /// <returns>The command's <c>FromCommitSequence</c> and <c>ToCommitSequence</c>.</returns>
  internal static (long? From, long? To) RedeliveryWindow(IntegrityManifest manifest) {
    ArgumentNullException.ThrowIfNull(manifest);
    long? from = manifest.SinceSequence is long since && since > 0 ? since - 1 : null;
    long? to = manifest.ComputedThrough is long through ? through - 1 : null;
    return (from, to);
  }
}

/// <summary>
/// The origin's bound on one windowed audit answer (#2107): at most
/// <see cref="StreamIntegrityOptions.MaxAuditWindowSequences"/> commit sequences from the window's start.
/// </summary>
/// <docs>resilience/stream-integrity#windowed-manifests</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs</tests>
internal static class AuditWindowCap {
  /// <summary>
  /// The exclusive end to read the window to, and the cap's end when the cap is what shortened it (null when the asked
  /// end was already inside the cap, or the cap's end saturates at the largest sequence).
  /// </summary>
  /// <param name="since">The window's inclusive start.</param>
  /// <param name="until">The asked exclusive end; null = through the settled head.</param>
  /// <param name="maxSequences">The cap, at least 1 (validated at host start).</param>
  /// <returns>The end to read to and, when the cap applied, the cap's end.</returns>
  internal static (long Until, long? CapEnd) Clamp(long since, long? until, int maxSequences) {
    if (since > long.MaxValue - maxSequences) {
      return (until ?? long.MaxValue, null);   // the cap's end would pass the largest sequence: nothing to shorten.
    }
    var capEnd = since + maxSequences;
    return until is long asked && asked <= capEnd ? (asked, null) : (capEnd, capEnd);
  }
}

/// <summary>
/// #2008, #2814: the one rule for which event types an origin reports in its answers: with owned domains, only the types
/// in them (the rest of its lane was received from their authors); with none, every type. The answering side filters its
/// digests by it, and the consumer reads a quiet answer by it, with the domains the origin announced, so the two sides of
/// a comparison never count different types.
/// </summary>
/// <docs>resilience/stream-integrity#a-quiet-answer-is-read-by-the-origins-ownership</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.QuietOwnership.cs</tests>
internal static class IntegrityAnsweredTypes {
  /// <summary>Whether an origin with <paramref name="ownedDomains"/> reports <paramref name="eventType"/>.</summary>
  /// <param name="eventType">A stored type name.</param>
  /// <param name="ownedDomains">The origin's owned domains; empty when it declares none.</param>
  /// <returns>True when the origin reports the type.</returns>
  internal static bool IsAnswered(string eventType, IReadOnlyCollection<string> ownedDomains) =>
    Whizbang.Core.Routing.OwnedNamespaceMatcher.IsLocalEventType(eventType, ownedDomains);
}

public sealed partial class IntegrityManifestRequestReceptor(
    IServiceScopeFactory scopeFactory,
    ILogger<IntegrityManifestRequestReceptor> logger) : IReceptor<RequestIntegrityManifest> {

  /// <summary>
  /// One manifest answer at a time per process. Requests arrive in bursts (every consumer audits
  /// on a similar cadence after a deploy), and each answer may recompute digests over the whole
  /// store; unbounded concurrency multiplies that footprint. Requests queue here — inbox
  /// redelivery semantics make waiting safe.
  /// </summary>
  private static readonly SemaphoreSlim _answerGate = new(1, 1);

  /// <inheritdoc />
  public async ValueTask HandleAsync(RequestIntegrityManifest message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    // #2365: the answer joins the asker's trace; every chunk carries this span back, with the ask's id.
    using var span = IntegrityTracing.StartAnswer(IntegrityTracing.KIND_MANIFEST, message.RequesterService,
      new IntegrityTraceLink(message.RequestId, message.TraceParent));
    await _answerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      await _handleCoreAsync(message, cancellationToken).ConfigureAwait(false);
    } finally {
      _answerGate.Release();
    }
  }

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Answering a request chooses between the windowed digest path, a full recompute and the stored digests, each of which can come back empty and fall through to the next, then pages the answer. The fall-through order is the method.")]
  private async Task _handleCoreAsync(RequestIntegrityManifest message, CancellationToken cancellationToken) {
    var answerTimer = System.Diagnostics.Stopwatch.StartNew();
    await using var scope = scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var coordinator = services.GetService<IWorkCoordinator>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    if (coordinator is null || transport is null || serializer is null) {
      LogMissingInfrastructure(logger, coordinator is null, transport is null, serializer is null);
      return;
    }

    // #3215: every part of the answer is measured against the transport's message size limit before it is sent.
    var wire = IntegrityWire.From(services, transport, serializer, options);
    var originName = services.GetService<IServiceInstanceProvider>()?.ServiceName ?? string.Empty;
    var settle = TimeSpan.FromMinutes(options.AuditSettleWindowMinutes);
    var eventTypes = await _requestedTypesAsync(coordinator, message, cancellationToken).ConfigureAwait(false);
    // #2362: answer only while the pair applies the same rules to the types it shares. A requester that sent its rules is
    // answered with this side's, so it reports the same halt; one that sent none predates them and is not answered.
    var pairGuard = IntegrityPairGuard.Resolve(services);
    var admitted = await pairGuard.AdmitAsync(coordinator, message.RequesterService, IntegrityPairSide.Origin, message.RuleFingerprint, cancellationToken)
      .ConfigureAwait(false);
    // #2615: answered under the version just negotiated with the requester, so a requester on an older release reads its
    // own version; a requester that shares none is answered at this service's newest, with the range it supports.
    var rules = pairGuard.StampFor(message.RequesterService, IntegrityPairSide.Origin, eventTypes);
    if (!admitted.IsAgreed) {
      if (message.RuleFingerprint is not null) {
        await _publishHaltedAnswerAsync(services, coordinator, transport, serializer, options, message, rules, cancellationToken)
          .ConfigureAwait(false);
      }
      return;
    }
    // #2657: of the asker's candidates, the events this store holds as received from it: the proof it wrote them.
    var receivedFromRequester = await _receivedFromRequesterAsync(coordinator, message, eventTypes, cancellationToken).ConfigureAwait(false);
    // #3044: where this origin holds each stream the asker could not settle the start of, and how far it cut each, answered
    // on every chunk. Nothing is read for an ask that asked nothing.
    IReadOnlyList<StreamStartAnswer>? streamStarts = message.StreamStartQuestions is { Count: > 0 } questions
      ? await coordinator.IntegrityStreamStartsAsync(
          [.. questions.Take(RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS)], cancellationToken).ConfigureAwait(false)
      : null;
    IReadOnlyList<StreamDigest> digests;
    var recomputed = message.UseRecompute;
    long? computedThrough = null;
    Guid? resumeAfter = null;
    var answeredWindowed = false;
    var windowCapped = false;
    var shortened = false;
    var nothingSettledAbove = false;
    IReadOnlyList<Guid>? answeredStreams = null;
    DateTimeOffset? settledBefore = null;
    var countedArchive = false;

    if (message.Windowed && message.Level == ManifestLevel.Types && !message.Recheck
        && _sealTheConsumerHolds(message) is long consumerSeal) {
      // #2363: a type-level audit reports how far that consumer has verified this service's history; a cut of local
      // history may wait for it (Sealing:CutWaitsForConsumers).
      await coordinator.RecordConsumerSealAsync(message.RequesterService, consumerSeal, cancellationToken)
        .ConfigureAwait(false);
    }

    // #2927: a type-level window over history this origin sealed into epochs folds whole epochs, which keep what its cuts
    // removed, for an asker that reads an aligned answer.
    var grid = message.Windowed && message.Level == ManifestLevel.Types && message.AlignsToEpochs
      ? await coordinator.GetIntegrityEpochGridAsync(cancellationToken).ConfigureAwait(false)
      : null;
    var since = grid?.AlignStart(message.SinceSequence) ?? message.SinceSequence;

    if (message.Windowed) {
      // #80-B negotiated scope: answer only [SinceSequence, UntilSequence) — epoch-served, so the
      // cost is the open window, not the store. A null result means the engine cannot window —
      // the honest fallback is the legacy full answer below (correct, just unbounded) — never a
      // fabricated watermark the engine cannot stand behind.
      // #2929: an ask for named streams' whole history is bounded by the streams it names, so the cap does not shorten it.
      var (until, capEnd) = message.WholeStreams && message.Level == ManifestLevel.Streams && message.StreamIds is { Count: > 0 }
        ? (message.UntilSequence ?? long.MaxValue, (long?)null)
        : AuditWindowCap.Clamp(since, message.UntilSequence, options.MaxAuditWindowSequences);
      // #2813: a walk past a shortened window hints its width, so the first fold is about what one chunk holds.
      var hintedEnd = _hintedEnd(message, since, until);
      until = hintedEnd ?? until;
      if (grid is not null) {
        // #2927: the window ends on an epoch boundary too. A shortened end is the end the answer reports.
        var aligned = grid.AlignEnd(since, until);
        hintedEnd = hintedEnd is null ? null : aligned;
        capEnd = capEnd is null ? null : aligned;
        until = aligned;
      }
      // #2815: a stream-level ask that names its streams is answered for those alone, in one page, when this engine can.
      // #3052: and counts their archived history (the archives and what a purge kept), when the asker asked and this engine
      // can, as a drill-down page does: a re-check of a row on such a stream otherwise reads it as holding nothing.
      WindowedDigestResult? byStream = null;
      if (message.Level == ManifestLevel.Streams && message.StreamIds is { Count: > 0 } named) {
        byStream = message.CountsArchivedHistory
          ? await coordinator.ComputeStreamDigestsWindowedForStreamsCountingArchivedAsync(
              eventTypes, message.SinceSequence, until, named, settle, cancellationToken).ConfigureAwait(false)
          : null;
        countedArchive = byStream is not null;
        byStream ??= await coordinator.ComputeStreamDigestsWindowedForStreamsAsync(
          eventTypes, message.SinceSequence, until, named, settle, cancellationToken).ConfigureAwait(false);
      }
      answeredStreams = byStream is null ? null : message.StreamIds;
      // #3034: a stream-level page counts this service's archived history too, when the asker asked and this engine can.
      var withArchive = byStream is null && message.Level == ManifestLevel.Streams && message.CountsArchivedHistory
        ? await coordinator.ComputeStreamDigestsWindowedCountingArchivedAsync(
            eventTypes, message.SinceSequence, until, message.ResumeAfterStreamId,
            message.MaxDigests ?? options.MaxDigestsPerManifest, settle, cancellationToken).ConfigureAwait(false)
        : null;
      countedArchive |= withArchive is not null;
      var windowed = byStream ?? withArchive ?? (message.Level == ManifestLevel.Types
        ? await coordinator.ComputeTypeDigestsWindowedAsync(
            null, eventTypes, since, until, settle,
            cancellationToken).ConfigureAwait(false)
        : await coordinator.ComputeStreamDigestsWindowedAsync(
            null, eventTypes, message.SinceSequence, until,
            message.ResumeAfterStreamId, message.MaxDigests ?? options.MaxDigestsPerManifest, settle,
            cancellationToken).ConfigureAwait(false));
      if (windowed is { Digests.Count: 0 } && windowed.ComputedThrough <= since) {
        // #2349: nothing settled at or above the asker's start. The engine folds nothing for such a window (it reads the
        // settled head first and returns before the fold), and a type-level ask is answered with exactly that, so the
        // asker can tell an unchanged origin from a lost answer and stop asking it until something moves. A drill-down
        // page or a ledger re-check has no use for the reply, and stays silent as before.
        services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>()?.ManifestAnswersUnchanged.Add(1,
          new KeyValuePair<string, object?>("level", message.Level.ToString()));
        if (message.Level != ManifestLevel.Types || message.Recheck) {
          // #2665: silent, but for the proof a re-check asked for, which travels alone.
          await _publishProofAloneAsync(services, coordinator, transport, serializer, options, message, rules, receivedFromRequester,
            cancellationToken).ConfigureAwait(false);
          return;
        }
        nothingSettledAbove = true;
      }
      if (windowed is { Digests.Count: > 0 } && message.Level == ManifestLevel.Types) {
        // #2813: a window seals only from an answer that arrives whole, in one chunk; shorten it until it fits one.
        // #3215: and until it fits one message of the transport, measured with the digests and the rules, which no part of
        // the answer can leave out.
        bool FitsOne(IReadOnlyList<StreamDigest> owned) => owned.Count <= options.MaxDigestsPerManifest
          && wire.Fits(new IntegrityManifest {
            ManifestStreamId = Guid.Empty,
            OriginServiceId = Guid.Empty,
            OriginServiceName = originName,
            Digests = [.. owned],
            Level = ManifestLevel.Types,
            SinceSequence = long.MaxValue,
            ComputedThrough = long.MaxValue,
            ChunkCount = 1,
            RuleFingerprint = rules,
            RequestId = message.RequestId,
            TraceParent = IntegrityTracing.CurrentTraceParent,
          }, message.RequesterService);
        var fitted = await _fitOneChunkAsync(services, coordinator, FitsOne, eventTypes, since, windowed, settle, grid,
          cancellationToken).ConfigureAwait(false);
        shortened = !ReferenceEquals(fitted, windowed);
        windowed = fitted;
      }
      if (windowed is not null) {
        digests = windowed.Digests;
        computedThrough = windowed.ComputedThrough;
        // #2107: the answer stopped at the cap, not at the settled head: more settled history follows. #2813: or was
        // shortened, to fit one chunk or at the width the ask hinted, with the same meaning.
        shortened |= windowed.ComputedThrough == hintedEnd;
        windowCapped = shortened || (capEnd is long cap && windowed.ComputedThrough == cap);
        resumeAfter = windowed.ResumeAfterStreamId;
        recomputed = true;   // windowed answers are compute-class by construction
        answeredWindowed = true;
      } else {
        digests = [];
      }
    } else {
      digests = [];
    }

    if (!answeredWindowed) {
      if (!message.UseRecompute) {
        digests = message.Level == ManifestLevel.Types
          ? await coordinator.GetTypeDigestsAsync(null, eventTypes, cancellationToken).ConfigureAwait(false)
          : await coordinator.GetStreamDigestsAsync(null, eventTypes, cancellationToken).ConfigureAwait(false);
        // Empty table read: either genuinely nothing emitted OR the provider has no digest table
        // (the DIM default). The recompute distinguishes them — cheap when truly empty.
        recomputed = digests.Count == 0;
      }
      if (recomputed && message.Level == ManifestLevel.Types) {
        // Types-level answers roll up AT THE STORE — materializing one row per stream to answer a
        // types-level request has memory-killed origins with large stores.
        digests = await coordinator.ComputeTypeDigestsAsync(null, eventTypes, settle, cancellationToken).ConfigureAwait(false);
      } else if (recomputed) {
        // #2946: the settle cutoff travels with the answer, so the asker leaves out the same unsettled events however much later
        // it compares.
        var settled = await coordinator.ComputeStreamDigestsSettledAsync(null, eventTypes, settle, cancellationToken).ConfigureAwait(false);
        digests = settled.Digests;
        settledBefore = settled.SettledBefore;
      }
      // #2008: only owned types are this origin's emissions; the rest of the local lane was received from its authors.
      digests = _ownedOnly(services, digests);
      // #2928: a type-level re-check is answered whatever it finds: an answer naming no digest of a type it was asked about
      // is what lets the asker close a lane neither side holds anything of.
      if (digests.Count == 0 && !(message.Recheck && message.Level == ManifestLevel.Types)) {
        // Nothing this origin emitted for those types: silence, not an empty manifest. #2665: but for the proof a re-check
        // asked for, which travels alone.
        await _publishProofAloneAsync(services, coordinator, transport, serializer, options, message, rules, receivedFromRequester,
          cancellationToken).ConfigureAwait(false);
        return;
      }
    } else {
      // A windowed answer still publishes when the filter leaves nothing: only an answer carries the watermark.
      digests = _ownedOnly(services, digests);
    }

    var originServiceId = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    // #80-F: every answer carries the history generation — how a consumer distinguishes a
    // deliberate mutation of folded history (reset + re-verify) from damage (alarm).
    var originGeneration = await coordinator.GetIntegrityOriginGenerationAsync(cancellationToken).ConfigureAwait(false);
    // #2262: how far history was rewritten since the generation the asker recorded. Read AFTER the generation, so a rewrite
    // committed between the two reads is counted in the floor: the floor may then be lower than needed, never higher.
    var rewrite = message.KnownOriginGeneration is long knownGeneration
      ? await coordinator.GetIntegrityHistoryRewriteAsync(knownGeneration, cancellationToken).ConfigureAwait(false)
      : null;
    // #2365: this origin's rules noted beside its generation, so the answer says why history moved since the asker's.
    var rulesChangedAt = await coordinator.IntegrityNoteRulesAsync(pairGuard.ServiceFingerprint, originGeneration, cancellationToken)
      .ConfigureAwait(false);
    var historyMovedReason = IntegrityHistoryMoved.Reason(message.KnownOriginGeneration, originGeneration, rulesChangedAt);
    // All chunks of one manifest share the manifest stream (the origin id) as their session —
    // session-enabled subscriptions dead-letter sessionless deliveries, and a shared session
    // keeps chunk order.
    var chunks = 0;
    // #2927: the cuts this origin made before cuts carried their digest, which its answer describes without.
    var cutFloors = await _cutFloorsAsync(coordinator, message.Level, digests, cancellationToken).ConfigureAwait(false);
    // #3054: the streams of a stream-level answer whose archived history this origin cannot place in a window.
    var uncomparable = message.Level == ManifestLevel.Streams && digests.Count > 0
      ? (await coordinator.IntegrityUnplaceableArchivedStreamsAsync([.. digests.Select(d => d.StreamId).Distinct()], cancellationToken)
          .ConfigureAwait(false)).ToHashSet()
      : [];

    // do-while: a WINDOWED quiet window (zero digests, watermark advanced) must still publish —
    // only an answer can carry the watermark, and silence would freeze the asker's seal forever
    // on a quiet type. The legacy path never reaches here empty.
    var totalChunks = Math.Max(1, (digests.Count + options.MaxDigestsPerManifest - 1) / options.MaxDigestsPerManifest);
    // #3293: a windowed type-level answer in several chunks (one sealed epoch richer than one chunk, which no shortening
    // narrows) names itself and each chunk's place, so the asker certifies its window once every chunk of it matched. An id
    // per answer, never per request: an ask delivered twice is answered twice, maybe from two folds.
    var assembles = answeredWindowed && message.Level == ManifestLevel.Types && totalChunks > 1;
    Guid? answerId = assembles ? TrackedGuid.New() : null;
    var offset = 0;
    do {
      var chunk = digests.Skip(offset).Take(options.MaxDigestsPerManifest).ToList();
      var sent = await wire.PublishAsync(new IntegrityManifest {
        ManifestStreamId = originServiceId,
        OriginServiceId = originServiceId,
        OriginServiceName = originName,
        Digests = chunk,
        Level = message.Level,
        Recomputed = recomputed,
        SinceSequence = answeredWindowed ? since : null,
        ComputedThrough = computedThrough,
        ResumeAfterStreamId = resumeAfter,
        ChunkCount = totalChunks,
        OriginGeneration = originGeneration,
        RewrittenSinceGeneration = rewrite?.SinceGeneration,
        RewrittenFrom = rewrite?.RewrittenFrom,
        // #2964: and by type, so a consumer lowers its seal only for a rewrite of a type it consumes.
        RewriteScope = rewrite?.Scope,
        HistoryMovedReason = historyMovedReason,
        WindowCapped = windowCapped,
        WindowNumber = message.WindowNumber,
        Recheck = message.Recheck,
        // #2225: the walk's types, so each follow-up page asks for all of them, not only those this page held. #2928: and a
        // type-level re-check's, so the asker can tell a type this origin holds nothing of from one it was not asked.
        RequestedEventTypes = message.Level == ManifestLevel.Streams || message.Recheck ? eventTypes : null,
        NothingSettledAbove = nothingSettledAbove,
        ReceivedFromRequester = receivedFromRequester.Received,
        RequesterLaneDigests = receivedFromRequester.Lanes,
        OriginOwnEventIds = receivedFromRequester.Own,
        SettledBefore = settledBefore,
        // #2815: the stream this page starts after, so a re-check knows which streams the page's silence covers.
        PageAfterStreamId = answeredWindowed && message.Level == ManifestLevel.Streams
          ? message.ResumeAfterStreamId ?? Guid.Empty
          : null,
        RequestedStreamIds = answeredStreams,
        Shortened = shortened,
        // #3034: this window counts this service's archived history of each stream it names.
        CountsArchivedHistory = countedArchive,
        AuditPositionsWalked = message.AuditPositionsWalked,
        // #2865: a narrowed ask covers part of a window that did not match; its answer says so.
        NarrowingUntil = message.NarrowingUntil,
        EpochWidth = answeredWindowed ? grid?.Width : null,
        EpochSealedEnd = answeredWindowed ? grid?.SealedEnd : null,
        CutFloors = _floorsFor(cutFloors, message.Level, chunk),
        StreamStarts = streamStarts,
        UncomparableStreamIds = _uncomparableIn(uncomparable, chunk),
        RuleFingerprint = rules,
        RequestId = message.RequestId,
        TraceParent = IntegrityTracing.CurrentTraceParent,
        AnswerId = answerId,
        ChunkIndex = assembles ? offset / options.MaxDigestsPerManifest : null,
        AnswerDigestCount = assembles ? digests.Count : null,
      }, new IntegrityWireAddress(message.RequesterService, message.Topic, originServiceId), cancellationToken)
        .ConfigureAwait(false);
      chunks += sent.Parts;
      offset += options.MaxDigestsPerManifest;
    } while (offset < digests.Count);
    var answerMetrics = services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    answerMetrics?.ManifestChunksSent.Add(chunks,
      new KeyValuePair<string, object?>("level", message.Level.ToString()));
    answerMetrics?.ManifestAnswerDuration.Record(answerTimer.Elapsed.TotalSeconds,
      new KeyValuePair<string, object?>("level", message.Level.ToString()),
      new KeyValuePair<string, object?>("windowed", answeredWindowed),
      new KeyValuePair<string, object?>("recompute", recomputed));
    LogManifestSent(logger, digests.Count, chunks, message.RequesterService);
  }

  /// <summary>The most uncarried cuts one answer announces (#2927). More are left out, and their history stays a surplus
  /// at the consumer: an unannounced cut can only hold a seal, never mask a gap.</summary>
  internal const int MAX_CUT_FLOORS_PER_ANSWER = 5_000;

  /// <summary>
  /// #2927: the uncarried cuts an answer announces: every one (up to the bound) for a type-level answer, whose roll-ups
  /// fold every stream of their types; those of the streams it names for a stream-level one.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.CutFloors.cs</tests>
  private static async Task<IReadOnlyList<StreamCutFloor>> _cutFloorsAsync(
      IWorkCoordinator coordinator, ManifestLevel level, IReadOnlyList<StreamDigest> digests, CancellationToken cancellationToken) {
    if (level == ManifestLevel.Types) {
      return await coordinator.IntegrityUncarriedCutFloorsAsync(null, MAX_CUT_FLOORS_PER_ANSWER, cancellationToken).ConfigureAwait(false);
    }
    return digests.Count == 0
      ? []
      : await coordinator.IntegrityUncarriedCutFloorsAsync(
          [.. digests.Select(d => d.StreamId).Distinct()], MAX_CUT_FLOORS_PER_ANSWER, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>#3054: the streams of one chunk this origin cannot compare; null when it names none, as from an origin that
  /// predates the field.</summary>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceUncomparableStreamTests.cs:AStreamTheOriginCannotPlaceItsArchivedHistoryOf_IsRecordedOnce_AndNotDrilledIntoEveryCycleAsync</tests>
  private static List<Guid>? _uncomparableIn(HashSet<Guid> uncomparable, List<StreamDigest> chunk) {
    List<Guid> named = [.. chunk.Select(d => d.StreamId).Distinct().Where(uncomparable.Contains)];
    return named.Count == 0 ? null : named;
  }

  /// <summary>#2927: the floors one chunk carries: all of them on a type-level answer, those of the chunk's streams on a
  /// stream-level page; null when none applies, as from an origin that predates the field.</summary>
  private static List<StreamCutFloor>? _floorsFor(IReadOnlyList<StreamCutFloor> floors, ManifestLevel level, List<StreamDigest> chunk) {
    List<StreamCutFloor> applies = level == ManifestLevel.Types
      ? [.. floors]
      : [.. floors.Where(f => chunk.Exists(d => d.StreamId == f.StreamId))];
    return applies.Count == 0 ? null : applies;
  }

  /// <summary>
  /// #2665: an origin with no digest to answer still sends the proof the request asked for: one answer with no digests,
  /// no watermark and no walk cursor, only the events it holds as received from the requester. The requester returns
  /// them to its own lane and, with nothing to compare, compares nothing. Sends nothing when there is no proof to carry.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.WrittenHere.cs:RequestReceptor_WithNoDigestsToAnswer_StillSendsTheProof_AloneAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.WrittenHere.cs:RequestReceptor_WithNoDigestsToAnswer_AndNothingProven_StaysSilentAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceWrittenHereProofTests.cs:Recheck_TheOriginHasNoDigestsToAnswer_StillReturnsTheNamedEventsAsync</tests>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One directed answer: the scope's services and the three collaborators the caller already resolved, the options, the request, the rules, the proof and cancellation.")]
  private static async Task _publishProofAloneAsync(
      IServiceProvider services, IWorkCoordinator coordinator, ITransport transport, IEnvelopeSerializer serializer,
      StreamIntegrityOptions options, RequestIntegrityManifest message, RuleFingerprint rules, RequesterProof proof,
      CancellationToken cancellationToken) {
    if (proof.Received is null && proof.Lanes is null) {
      return;
    }
    var originServiceId = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new IntegrityManifest {
      ManifestStreamId = originServiceId,
      OriginServiceId = originServiceId,
      OriginServiceName = instanceProvider?.ServiceName ?? string.Empty,
      Level = message.Level,
      ChunkCount = 1,
      WindowNumber = message.WindowNumber,
      Recheck = message.Recheck,
      ReceivedFromRequester = proof.Received,
      RequesterLaneDigests = proof.Lanes,
      OriginOwnEventIds = proof.Own,
      RuleFingerprint = rules,
      RequestId = message.RequestId,
      TraceParent = IntegrityTracing.CurrentTraceParent,
    }, new IntegrityWireAddress(message.RequesterService, message.Topic, originServiceId), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// #2362: the answer to a requester whose rules differ: no digests, only this origin's rules, so the requester names the
  /// same differing types and halts the pair too.
  /// </summary>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One directed answer: the scope's services and the three collaborators the caller already resolved, the options, the request, the rules and cancellation.")]
  private static async Task _publishHaltedAnswerAsync(
      IServiceProvider services, IWorkCoordinator coordinator, ITransport transport, IEnvelopeSerializer serializer,
      StreamIntegrityOptions options, RequestIntegrityManifest message, RuleFingerprint rules, CancellationToken cancellationToken) {
    var originServiceId = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new IntegrityManifest {
      ManifestStreamId = originServiceId,
      OriginServiceId = originServiceId,
      OriginServiceName = instanceProvider?.ServiceName ?? string.Empty,
      Level = message.Level,
      ChunkCount = 1,
      WindowNumber = message.WindowNumber,
      Recheck = message.Recheck,
      PairHalted = true,
      RuleFingerprint = rules,
      RequestId = message.RequestId,
      TraceParent = IntegrityTracing.CurrentTraceParent,
    }, new IntegrityWireAddress(message.RequesterService, message.Topic, originServiceId), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// What this origin proves it holds as received from the requester: which of the request's
  /// <see cref="RequestIntegrityManifest.WrittenHereCandidates"/> (#2657) and, for the request's
  /// <see cref="RequestIntegrityManifest.WrittenHereStreams"/>, the digest buckets it holds under the requester's lane
  /// (#2943). Each null when nothing was asked or nothing is held so.
  /// </summary>
  private sealed record RequesterProof(IReadOnlyList<Guid>? Received, IReadOnlyList<StreamDigest>? Lanes, IReadOnlyList<Guid>? Own = null);

  /// <summary>
  /// #2943: the most of its own event ids an origin answers beside the buckets it holds under a requester's lane. Buckets
  /// are answered whole or not at all, in order, until the next would pass the bound; the rest are answered on a later
  /// re-check, once the rows of those answered are healed.
  /// </summary>
  internal const int MAX_ORIGIN_OWN_EVENT_IDS = 10_000;

  /// <summary>
  /// #2657: which of the request's <see cref="RequestIntegrityManifest.WrittenHereCandidates"/> this store holds as
  /// received from the requester, at most <see cref="RequestIntegrityManifest.MAX_WRITTEN_HERE_CANDIDATES"/> of them
  /// looked up; and (#2943) the buckets it holds under the requester's lane for the request's streams, at most as many
  /// streams. Nothing is read for a request that asked nothing (an older requester asks nothing).
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceLaneSplitRealShapeTests.cs</tests>
  private static async Task<RequesterProof> _receivedFromRequesterAsync(
      IWorkCoordinator coordinator, RequestIntegrityManifest message, IReadOnlyList<string>? eventTypes,
      CancellationToken cancellationToken) {
    if (message.RequesterServiceId is not Guid requester) {
      return new RequesterProof(null, null);
    }
    IReadOnlyList<Guid>? received = null;
    if (message.WrittenHereCandidates is { Count: > 0 } candidates) {
      var held = await coordinator.IntegrityHeldAsReceivedFromAsync(
        requester, [.. candidates.Take(RequestIntegrityManifest.MAX_WRITTEN_HERE_CANDIDATES)], cancellationToken).ConfigureAwait(false);
      received = held.Count > 0 ? held : null;
    }
    if (message.WrittenHereStreams is not { Count: > 0 } streams) {
      return new RequesterProof(received, null);
    }
    var buckets = await coordinator.IntegrityRequesterLaneDigestsAsync(
      requester, eventTypes, [.. streams.Take(RequestIntegrityManifest.MAX_WRITTEN_HERE_CANDIDATES)], cancellationToken).ConfigureAwait(false);
    if (buckets.Count == 0) {
      return new RequesterProof(received, null);
    }
    // The origin's own events of those buckets, which the requester leaves out of what it proposes; buckets whole, in order,
    // within the bound.
    var own = await coordinator.IntegrityOwnEventIdsAsync(buckets, cancellationToken).ConfigureAwait(false);
    var byBucket = own.ToLookup(o => (o.StreamId, o.TenantScope, o.EventType), o => o.EventId);
    var lanes = new List<StreamDigest>();
    var ownIds = new List<Guid>();
    foreach (var bucket in buckets) {
      var ids = byBucket[(bucket.StreamId, bucket.TenantScope ?? string.Empty, bucket.EventType)].ToList();
      if (ownIds.Count + ids.Count > MAX_ORIGIN_OWN_EVENT_IDS) {
        break;
      }
      lanes.Add(bucket);
      ownIds.AddRange(ids);
    }
    return lanes.Count == 0 ? new RequesterProof(received, null) : new RequesterProof(received, lanes, ownIds);
  }

  /// <summary>
  /// #2816: the seal a type-level ask says its consumer holds on this origin: the seal the ask carries, or, from a
  /// consumer that predates the field, the start of an audit's first window, which is its seal. A later window of the
  /// walk starts where the last one stopped, verified or not, so it says nothing of the seal: null, recorded as nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-consumer-reports-the-seal-it-holds</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.ConsumerSeal.cs</tests>
  private static long? _sealTheConsumerHolds(RequestIntegrityManifest message) =>
    message.ConsumerSealedThrough ?? (message.WindowNumber <= 1 ? message.SinceSequence : null);

  /// <summary>
  /// #2813: the end of the first fold of a type-level ask that hints its width
  /// (<see cref="RequestIntegrityManifest.WindowWidthHint"/>): the hinted width from the window's start, when that is
  /// short of the end the cap already set; null otherwise, and for a hint that is not positive or would pass the largest
  /// sequence.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.WalkBudget.cs</tests>
  private static long? _hintedEnd(RequestIntegrityManifest message, long since, long until) =>
    message.Level == ManifestLevel.Types && message.WindowWidthHint is long hint and > 0
      && since <= long.MaxValue - hint && since + hint < until
      ? since + hint
      : null;

  /// <summary>
  /// #2813: a type-level window whose answer would take more than one chunk, shortened by halves from its start until
  /// the answer (the digests this origin reports) fits one: no more digests than a chunk holds, and (#3215) a message the
  /// transport takes (<paramref name="fitsOne"/>). A one-chunk answer seals its window on its own; a type-rich origin's whole
  /// window never did. A window this cannot narrow enough (one sealed epoch) goes out in chunks that name their answer, and
  /// the asker certifies it once every chunk of that answer matched (#3293). Shortening at
  /// the origin keeps the consumer stateless: a lost, skipped or reordered answer is simply asked again. The fold is
  /// repeated at most once per halving, each over half the positions of the last. The window is answered as it was when
  /// it is one position wide, or when the engine cannot fold the shorter window or has nothing settled in it.
  /// </summary>
  /// <returns>The shorter fold, or <paramref name="windowed"/> itself when it was not shortened.</returns>
  /// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.OneChunkWindow.cs</tests>
  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One fold of the asked window: the scope's services, the coordinator, what one chunk holds, the asked types and start, the fold to shorten, the settle horizon, the epoch grid it shortens on (#2927) and cancellation.")]
  private static async Task<WindowedDigestResult> _fitOneChunkAsync(
      IServiceProvider services, IWorkCoordinator coordinator, Func<IReadOnlyList<StreamDigest>, bool> fitsOne,
      IReadOnlyList<string>? eventTypes, long since, WindowedDigestResult windowed, TimeSpan settle, IntegrityEpochGrid? grid,
      CancellationToken cancellationToken) {
    var fitted = windowed;
    while (!fitsOne(_ownedOnly(services, fitted.Digests)) && fitted.ComputedThrough - since > 1) {
      var half = since + ((fitted.ComputedThrough - since) / 2);
      // #2927: on the epoch grid, a window shortens to an epoch boundary, and no further than one epoch.
      var end = grid?.AlignEnd(since, half) ?? half;
      if (end >= fitted.ComputedThrough) {
        break;
      }
      var shorter = await coordinator.ComputeTypeDigestsWindowedAsync(
        null, eventTypes, since, end, settle, cancellationToken).ConfigureAwait(false);
      if (shorter is null || shorter.ComputedThrough <= since) {
        break;
      }
      fitted = shorter;
    }
    return fitted;
  }

  private static IReadOnlyList<StreamDigest> _ownedOnly(IServiceProvider services, IReadOnlyList<StreamDigest> digests) {
    var owned = services.GetService<IOptions<Whizbang.Core.Routing.RoutingOptions>>()?.Value.OwnedDomains;
    return owned is not { Count: > 0 }
      ? digests
      : [.. digests.Where(d => IntegrityAnsweredTypes.IsAnswered(d.EventType, owned))];
  }

  /// <summary>
  /// The types to answer for: the requester's <see cref="RequestIntegrityManifest.EventTypes"/>, plus, for each
  /// namespace it absorbs (#2058), every type this origin audits in that namespace. Without namespaces the request's
  /// list is answered as it came, null (every type) included, so an older requester is answered as before.
  /// </summary>
  private static async Task<IReadOnlyList<string>?> _requestedTypesAsync(
      IWorkCoordinator coordinator, RequestIntegrityManifest message, CancellationToken cancellationToken) {
    if (message.EventNamespaces is not { Count: > 0 } namespaces) {
      return message.EventTypes;
    }
    var absorbed = new HashSet<string>(namespaces, StringComparer.OrdinalIgnoreCase);
    var own = await coordinator.GetOwnAuditedEventTypesAsync(cancellationToken).ConfigureAwait(false);
    return [.. (message.EventTypes ?? [])
      .Concat(own.Where(t => TypeNameFormatter.GetPayloadNamespace(t) is { } ns && absorbed.Contains(ns)))
      .Distinct(StringComparer.Ordinal)];
  }

  [LoggerMessage(EventId = 52, Level = LogLevel.Warning,
    Message = "RequestIntegrityManifest received but required infrastructure is missing " +
              "(coordinator={CoordinatorMissing}, transport={TransportMissing}, serializer={SerializerMissing}); ignored")]
  static partial void LogMissingInfrastructure(ILogger logger, bool coordinatorMissing, bool transportMissing, bool serializerMissing);

  [LoggerMessage(EventId = 53, Level = LogLevel.Information,
    Message = "Integrity manifest sent: {DigestCount} digest(s) in {ChunkCount} chunk(s) to '{RequesterService}'")]
  static partial void LogManifestSent(ILogger logger, int digestCount, int chunkCount, string requesterService);
}

/// <summary>
/// Stream-integrity Phase A, CONSUMER side — compares a received <see cref="IntegrityManifest"/>
/// chunk against this service's own from-that-origin digests. A bucket that is missing locally or
/// whose fold differs raises <see cref="IntegrityDivergenceDetected"/>; at
/// <see cref="IntegrityRepairMode.AutoRepairCapped"/> a stream-scoped
/// <see cref="RequestRedeliveryCommand"/> (repair semantics — receptors and all) goes back to the
/// origin, capped per chunk. Local EXTRAS are reported by the taxonomy as investigation items and
/// never auto-deleted; extra detection needs the full manifest set and rides a later increment.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs</tests>
public sealed partial class IntegrityManifestReceptor(
    IServiceScopeFactory scopeFactory,
    ILogger<IntegrityManifestReceptor> logger) : IReceptor<IntegrityManifest> {
  /// <summary>The divergence reason of a stream bucket holding as many events as the origin's under other identities.</summary>
  private const string IDENTITY_MISMATCH = "identity_mismatch";

  /// <summary>
  /// #2103: the most named events one repair request carries. A larger missing set is paged into several requests, so
  /// one request never grows with the divergence.
  /// </summary>
  internal const int MAX_NAMED_EVENTS_PER_REQUEST = 500;

  /// <summary>
  /// One manifest comparison at a time per process. Manifest chunks arrive in bursts (every
  /// origin answers a fresh audit at once), and a comparison against an unpopulated digest lane
  /// falls back to a full-store recompute; unbounded concurrency multiplies that footprint —
  /// observed live as consumers memory-cycling through their first full audit wave.
  /// </summary>
  private static readonly SemaphoreSlim _compareGate = new(1, 1);

  /// <inheritdoc />
  public async ValueTask HandleAsync(IntegrityManifest message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    // #2657: first, before any comparison (and whether or not this one runs), the events the origin holds as received
    // from this service go back to the local lane, so the comparison that follows judges the bucket without them.
    if (message.ReceivedFromRequester is { Count: > 0 } proven) {
      await _returnProvenWrittenHereAsync(message, proven, cancellationToken).ConfigureAwait(false);
    }
    // #2943: and the events the origin holds under this service's lane where it no longer stores them (an archived
    // stream), proven by the bucket they fold to.
    if (message.RequesterLaneDigests is { Count: > 0 } lanes) {
      await _returnByRequesterLaneAsync(message, lanes, cancellationToken).ConfigureAwait(false);
    }
    // #3044: the answer to the stream start questions the audit's ask carried, recorded before anything is compared, so a
    // start the origin says was lost is repaired by this same audit. Only a type-level audit answer of an admitted pair
    // answers them; an answer without the field is one from an origin that cannot.
    if (message.Level == ManifestLevel.Types && !message.Recheck && !message.PairHalted && message.RequestId is Guid requestId) {
      await _settleStreamStartsAsync(message, requestId, cancellationToken).ConfigureAwait(false);
    }
    if (message.Digests.Count == 0 && !_isQuietWindow(message) && !_continuesAWalk(message) && !message.PairHalted
        && !_isCompleteRecheck(message) && !_isCompleteTypeRecheck(message)) {
      return;
    }
    // NON-QUEUEING by design. Waiting here looked free but was not: every queued manifest held
    // its fully-deserialized digest payload while it waited, and when manifests arrive faster
    // than one comparison completes, that queue IS the heap — observed live as a fleet-wide
    // OOM-crashloop whose restart storm then amplified the very arrival rate it could not serve.
    // A skipped chunk is the DOCUMENTED benign case (comparison is per-bucket independent; its
    // buckets simply re-audit next cycle), so the memory-safe move is to decline, not to wait.
    if (!await _compareGate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false)) {
      LogCompareBusySkipped(logger, message.OriginServiceName, message.Digests.Count);
      _declinedMetrics()?.ComparesDeclined.Add(1,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
      return;
    }
    // #2365: the comparison joins the trace the origin's answer carried; a repair it requests runs under it.
    using var span = IntegrityTracing.StartAudit(IntegrityTracing.KIND_MANIFEST, message.OriginServiceName,
      new IntegrityTraceLink(message.RequestId, message.TraceParent));
    IntegrityTracing.SetCount(span, IntegrityTracing.ATTR_STREAMS, message.Digests.Count);
    var compareTimer = System.Diagnostics.Stopwatch.StartNew();
    try {
      await _handleCoreAsync(message, cancellationToken).ConfigureAwait(false);
    } finally {
      _compareGate.Release();
      // Recorded gate-to-done: when p99 approaches the manifest arrival interval, chunks are
      // being declined at the gate — the compare-slower-than-arrival pressure reading.
      _declinedMetrics()?.ManifestCompareDuration.Record(compareTimer.Elapsed.TotalSeconds,
        new KeyValuePair<string, object?>("level", message.Level.ToString()));
    }
  }

  /// <summary>
  /// A windowed type-level answer with no digests (#2107): the origin holds no event of the asked types in the window.
  /// It is still compared, because only its watermark can move the seal past a window with nothing to audit, and a
  /// capped window like that would otherwise be asked for again on every audit.
  /// </summary>
  private static bool _isQuietWindow(IntegrityManifest message) =>
    message.Digests.Count == 0 && message.Level == ManifestLevel.Types && message.ComputedThrough is not null;

  /// <summary>
  /// #2225: a stream-level page that says the walk has more pages (a cursor) and which types the walk asks for (an origin
  /// that echoes them). With no digest of its own to compare it is still followed, so the walk is not cut short by one
  /// empty page.
  /// </summary>
  private static bool _continuesAWalk(IntegrityManifest message) =>
    message.Level == ManifestLevel.Streams && message.ResumeAfterStreamId is not null && message.RequestedEventTypes is { Count: > 0 };

  /// <summary>
  /// #2815: a windowed stream-level re-check page, in one chunk, that names the types it was asked for and states the
  /// stream it starts after. With its resume cursor, those bound the streams it covered, so a stream inside them it does
  /// not name holds nothing at the origin in the window.
  /// </summary>
  private static bool _judgesUnnamed(IntegrityManifest message) =>
    message.Recheck && message.Level == ManifestLevel.Streams && message.ComputedThrough is not null && message.ChunkCount == 1
    && message.PageAfterStreamId is not null && message.RequestedEventTypes is { Count: > 0 };

  /// <summary>
  /// #2702: a stream-level re-check answer that is the whole answer (one chunk, no cursor) and names the types it was
  /// asked for. Its silence about a stream is then an answer: the origin holds nothing of it the re-check covered.
  /// </summary>
  private static bool _isCompleteRecheck(IntegrityManifest message) =>
    message.Recheck && message.Level == ManifestLevel.Streams && message.ChunkCount == 1
    && message.ResumeAfterStreamId is null && message.RequestedEventTypes is { Count: > 0 };

  /// <summary>
  /// #2928: a type-level re-check answer over the whole history (no window) that is the whole answer (one chunk) and names
  /// the types it was asked for. A type it names no digest of holds nothing digest-eligible at the origin.
  /// </summary>
  private static bool _isCompleteTypeRecheck(IntegrityManifest message) =>
    message.Recheck && message.Level == ManifestLevel.Types && message.ComputedThrough is null && message.ChunkCount == 1
    && message.RequestedEventTypes is { Count: > 0 };

  /// <summary>Metrics for the gate path, which runs before any scope exists. Root-resolved and
  /// cached — StreamIntegrityMetrics is a singleton wherever it is registered at all.</summary>
  private Whizbang.Core.Observability.StreamIntegrityMetrics? _gateMetrics;
  private bool _gateMetricsResolved;

  private Whizbang.Core.Observability.StreamIntegrityMetrics? _declinedMetrics() {
    if (!_gateMetricsResolved) {
      using var scope = scopeFactory.CreateScope();
      _gateMetrics = scope.ServiceProvider.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
      _gateMetricsResolved = true;
    }
    return _gateMetrics;
  }

  /// <summary>
  /// #2964: how far this service's seal for the answering origin must fall: the lowest position a rewrite since the
  /// generation it recorded touched, among the rewrites whose types are not known and those of a type this service keeps.
  /// Null when none of them touched anything it verified: the guard then adopts the generation and keeps the seal. An answer
  /// without the scope (an origin that predates it) gives the whole floor, as before.
  /// </summary>
  /// <param name="message">The origin's answer.</param>
  /// <param name="keeps">Whether this service compares a type against the origin: it keeps the type, and (#3024) the origin
  /// is authoritative for it.</param>
  /// <returns>The floor, or null.</returns>
  /// <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.RewriteScope.cs</tests>
  internal static long? RewriteFloorFor(IntegrityManifest message, Predicate<string> keeps) {
    if (message.RewriteScope is not { } scope) {
      return message.RewrittenFrom;
    }
    return scope.Types.Where(t => keeps(t.EventType)).Select(t => (long?)t.RewrittenFrom).Append(scope.UnscopedFrom).Min();
  }

  /// <summary>
  /// #3024: the rewritten ranges this service's guard subtracts from what it verified against the answering origin: those of
  /// a type it compares against the origin, and those whose types are not known. Null when the answer carries no ranges (an
  /// origin that predates them): the guard then lowers the seal to <see cref="RewriteFloorFor"/>'s floor, as before.
  /// </summary>
  /// <param name="message">The origin's answer.</param>
  /// <param name="keeps">Whether this service compares a type against the origin, as for <see cref="RewriteFloorFor"/>.</param>
  /// <returns>The ranges counted, or null.</returns>
  /// <docs>resilience/stream-integrity#a-seal-keeps-what-a-rewrite-did-not-reach</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.RewriteRanges.cs</tests>
  internal static List<IntegrityRewriteRange>? RewriteRangesFor(IntegrityManifest message, Predicate<string> keeps) =>
    message.RewriteScope?.Ranges?.Where(r => r.EventType is null || keeps(r.EventType)).ToList();

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Comparing a manifest decides first whether to act at all (collaborators wired, not our own manifest, generation coherent, the level), then per digest whether it matches, whether it falls inside the settle window, and whether the difference is a deficit worth stamping for repair. Each stage narrows the set the next one walks, and the settle rule needs both sides' timestamps.")]
  private async Task _handleCoreAsync(IntegrityManifest message, CancellationToken cancellationToken) {
    await using var scope = scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var coordinator = services.GetService<IWorkCoordinator>();
    var dispatcher = services.GetService<IDispatcher>();
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    if (coordinator is null || dispatcher is null || !options.AuditEnabled) {
      return;
    }

    var self = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    if (message.OriginServiceId == self) {
      return;   // own manifest looping back — nothing to compare against ourselves.
    }

    // #2362: compare only while the pair applies the same rules to the types it shares. An answer without the origin's
    // rules comes from a release that predates them and may fold another way; an origin that halted the pair answers
    // only to carry its rules, so this side reports the same halt.
    var verdict = await IntegrityPairGuard.Resolve(services)
      .AdmitAsync(coordinator, message.OriginServiceName, IntegrityPairSide.Consumer, message.RuleFingerprint, cancellationToken)
      .ConfigureAwait(false);
    if (!verdict.IsAgreed || message.PairHalted) {
      return;
    }

    // #2979: the answer to a verification ask settles a placement; it is not an audit window, and is compared no further.
    if (await VerifiedPlacementSettlement.TrySettleAsync(services, options, message, logger, cancellationToken).ConfigureAwait(false)) {
      return;
    }

    // #2058: compare only what the receive boundary keeps (what this service consumes, or a namespace it absorbs). An
    // origin answering an older, wider request still names other types; a divergence in one of them can never heal,
    // because its redelivery is discarded on receive.
    var keeps = ConsumedMessageTypes.Keeps(services);
    // #2702: the streams the answer named, before anything is left out of it: a stream named is not absent.
    var answered = message;
    var kept = message.Digests.Where(d => keeps(d.EventType)).ToList();
    // #2225: a walk page left with nothing to compare still carries the walk's cursor; it is followed below.
    if (kept.Count == 0 && !_isQuietWindow(message) && !_continuesAWalk(message) && !_isCompleteRecheck(message)
        && !_isCompleteTypeRecheck(message)) {
      return;
    }
    if (kept.Count < message.Digests.Count) {
      message = message with { Digests = kept };
    }

    // #80-F: the generation guard runs before ANY comparison. A changed generation means the
    // origin's history legitimately moved (a close, a reclassification) — this round's windows
    // and folds were aligned to the OLD world, and comparing them would alarm on deliberate
    // change. The guard lowers the seal once, and (#3024) the audit's walk re-verifies from there at once.
    // #2032: an older origin may still advertise types another service owns, or types this service owns itself; it is
    // not authoritative for them, and repair is asked of the owner, so those digests are not compared here (a ledger row
    // they left would never clear). Read before the generation guard (#3024), which counts a rewrite only of a type the
    // comparison would read.
    var claims = await coordinator.GetIntegrityDomainClaimsAsync(cancellationToken).ConfigureAwait(false);
    var ownership = new IntegrityDomainOwnership(claims);
    var ownDomains = services.GetService<IOptions<Whizbang.Core.Routing.RoutingOptions>>()?.Value.OwnedDomains
      ?? (IReadOnlyCollection<string>)[];

    if (message.OriginGeneration is long carriedGeneration) {
      // #2262: with the origin's rewrite floor, the guard lowers the seal only as far as the rewrite reached. #2964: and
      // only for a rewrite of a type this service consumes. #3024: and the origin is authoritative for, since the
      // comparison ignores the origin's counts of a type another service owns, so its rewrite of one changes nothing this
      // service verified against it.
      var origin = message.OriginServiceId;
      bool Counts(string t) => keeps(t) && !ownership.IsNotAuthoritative(t, origin, ownDomains);
      // #3024: and, from an origin that records them, only over the ranges the rewrites reached.
      var rewrite = message.RewrittenSinceGeneration is long rewrittenSince
        ? new IntegrityHistoryRewrite(rewrittenSince, RewriteFloorFor(message, Counts)) { Ranges = RewriteRangesFor(message, Counts) }
        : null;
      var coherent = await coordinator.EnsureIntegritySealGenerationAsync(
        message.OriginServiceId, carriedGeneration, rewrite, cancellationToken).ConfigureAwait(false);
      if (!coherent) {
        LogGenerationChanged(logger, message.OriginServiceName, carriedGeneration);
        // #2365: the guard lowered the seal because the origin's history moved, for the reason its answer gives.
        services.GetService<StreamIntegrityMetrics>()?.RecordSealLowered(IntegrityHistoryMoved.Counted(message.HistoryMovedReason));
        // #3024 (owner's decision): the audit that learns of the rewrite starts re-verifying in the same cycle.
        await _reverifyFromTheLoweredSealAsync(services, options, coordinator, message, cancellationToken).ConfigureAwait(false);
        return;
      }
    }

    // #2032: the digests of types the origin is not authoritative for are not compared (claims read above).
    if (message.Digests.Any(d => ownership.IsNotAuthoritative(d.EventType, message.OriginServiceId, ownDomains))) {
      message = message with {
        Digests = [.. message.Digests.Where(d => !ownership.IsNotAuthoritative(d.EventType, message.OriginServiceId, ownDomains))],
      };
      if (message.Digests.Count == 0 && !_continuesAWalk(message) && !_isCompleteRecheck(message)) {
        return;
      }
    }

    // #2588: the events this side excluded from integrity come out of the origin's answer here, once, before any
    // comparison reads it; a bucket holding a mark the origin has not placed yet is undecided.
    var exclusions = await IntegrityExclusionAdjustment.ApplyAsync(services, message, cancellationToken).ConfigureAwait(false);
    message = exclusions.Message;

    // #2702: a complete re-check answer heals the rows whose bucket neither side holds; with no digest left, that is all.
    // #2815: a page that states its stream bounds leaves its silence to the store, which judges it by each row's window.
    var absentHealed = 0;
    bool Compares(string t) => keeps(t) && !ownership.IsNotAuthoritative(t, answered.OriginServiceId, ownDomains);
    if (_isCompleteRecheck(answered) && !_judgesUnnamed(answered)) {
      absentHealed = await _healAbsentOnBothSidesAsync(services, coordinator, answered, Compares, cancellationToken).ConfigureAwait(false);
      if (message.Digests.Count == 0) {
        services.GetService<StreamIntegrityMetrics>()?.LedgerRowsRecheckCleared.Add(absentHealed,
          new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
        return;
      }
    } else if (_judgesUnnamed(answered) && message.Digests.Count == 0) {
      var (cleared, _) = await _proveRecheckWindowAsync(services, coordinator, answered, [], Compares, cancellationToken)
        .ConfigureAwait(false);
      services.GetService<StreamIntegrityMetrics>()?.LedgerRowsRecheckCleared.Add(cleared,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
      if (!_continuesAWalk(message)) {
        return;
      }
    }

    // #2928: a whole-history type-level re-check answer names every type it was asked about; one it names no digest of
    // holds nothing digest-eligible at the origin, and when this service holds nothing of it either, its rows are closed.
    if (_isCompleteTypeRecheck(answered)) {
      var unanswered = answered.RequestedEventTypes!
        .Where(t => Compares(t) && !answered.Digests.Any(d => string.Equals(d.EventType, t, StringComparison.Ordinal)))
        .Distinct(StringComparer.Ordinal).ToList();
      if (unanswered.Count > 0) {
        _recordHeals(services, await coordinator.IntegrityHealTypesAbsentOnBothSidesAsync(
          answered.OriginServiceId, unanswered, cancellationToken).ConfigureAwait(false));
      }
      if (message.Digests.Count == 0) {
        return;
      }
    }

    // #2225: a stream-level page with nothing to compare (it held no digest, or every one was left out above) still says,
    // by its cursor, that the walk has more pages. Only an origin that echoes the walk's types can be followed: such a
    // page names no type of its own, and asking for none would ask for nothing.
    if (message.Digests.Count == 0 && _continuesAWalk(message)) {
      await _followResumeCursorAsync(services, options, message, [.. message.RequestedEventTypes!], cancellationToken)
        .ConfigureAwait(false);
      return;
    }

    var types = message.Digests.Select(d => d.EventType).Distinct(StringComparer.Ordinal).ToList();
    var settle = TimeSpan.FromMinutes(options.AuditSettleWindowMinutes);

    if (message.Level == ManifestLevel.Types) {
      // #2814: the types the origin reports, by the rule its answer was filtered by and the domains it announced, and of
      // those the ones it stands for here: what a quiet answer is read against.
      var originDomains = claims.Where(c => c.OwnerServiceId == message.OriginServiceId).Select(c => c.Domain).ToList();
      bool OriginReports(string t) => !ownership.IsNotAuthoritative(t, message.OriginServiceId, ownDomains)
        && IntegrityAnsweredTypes.IsAnswered(t, originDomains);
      await _handleTypeLevelAsync(services, options, message, new TypeLevelScope(types, settle, exclusions.Pending, OriginReports),
        cancellationToken).ConfigureAwait(false);
      return;
    }

    // Stream level. The local fold is bounded by the CHUNK: a lane can hold a million streams,
    // the chunk names at most the origin's chunk size, and the comparison only needs those.
    // Observed live (fleet-wide OOM-crashloop): the windowed compare folded the WHOLE window and
    // the legacy fallback recomputed the WHOLE store to check one 500-stream chunk. A windowed
    // manifest (#80-B) still compares window-vs-window — via the chunk-bounded fold's sequence
    // range — because window counts against all-history folds would fabricate mismatches on any
    // stream with prior history.
    var chunkStreams = message.Digests.Select(d => d.StreamId).Distinct().ToList();
    IReadOnlyList<StreamDigest> local;
    if (message.ComputedThrough is long streamWindowEnd) {
      // #3034: an answer that counted the origin's archived history is compared with this store's counted the same way; a
      // stream either side cannot fold by window is compared by neither.
      var archived = message.CountsArchivedHistory
        ? await coordinator.ComputeStreamDigestsForChunkCountingArchivedAsync(
            message.OriginServiceId, chunkStreams, message.SinceSequence ?? 0, streamWindowEnd, settle,
            cancellationToken).ConfigureAwait(false)
        : null;
      if (archived is { Unfoldable.Count: > 0 }) {
        var leftOut = archived.Unfoldable.ToHashSet();
        message = message with { Digests = [.. message.Digests.Where(d => !leftOut.Contains(d.StreamId))] };
      }
      var bounded = archived?.Digests ?? await coordinator.ComputeStreamDigestsForChunkAsync(
        message.OriginServiceId, chunkStreams, message.SinceSequence ?? 0, streamWindowEnd, settle,
        cancellationToken).ConfigureAwait(false);
      if (bounded is null) {
        // This engine cannot fold the manifest's window; comparing incomparable ranges would
        // alarm on phantoms. Skip — the origin re-answers next cycle, legacy if we keep failing.
        LogWindowedCompareUnsupported(logger, message.OriginServiceName);
        return;
      }
      local = bounded;
    } else if (message.Recomputed) {
      // Sweep manifests compare recompute-to-recompute — now bounded to the chunk's streams.
      // The whole-store recompute survives ONLY as the compat path for engines without the
      // bounded fold; it is the memory-killer on large lanes.
      // #2946: the answer's settle cutoff, when it carries one: the origin left out what was created after it, by its clock at
      // the moment it folded, so measuring the settle window again now would count events the answer could not.
      var atCutoff = message.SettledBefore is DateTimeOffset settledBefore
        ? await coordinator.ComputeStreamDigestsForChunkSettledBeforeAsync(
            message.OriginServiceId, chunkStreams, settledBefore, cancellationToken).ConfigureAwait(false)
        : null;
      local = atCutoff
        ?? await coordinator.ComputeStreamDigestsForChunkAsync(
          message.OriginServiceId, chunkStreams, sinceSequence: null, untilSequence: null, settle,
          cancellationToken).ConfigureAwait(false)
        ?? await coordinator.ComputeStreamDigestsAsync(message.OriginServiceId, types, settle, cancellationToken).ConfigureAwait(false);
    } else {
      // Table manifests keep table-to-table semantics (settle-skip rides UpdatedAt). Only the
      // UNPOPULATED-table fallback changes: it used to be the whole-store recompute — the other
      // shape of the same OOM — and is now the chunk-bounded fold over full history.
      var table = await coordinator.GetStreamDigestsAsync(message.OriginServiceId, types, cancellationToken).ConfigureAwait(false);
      local = table.Count > 0
        ? table
        : await coordinator.ComputeStreamDigestsForChunkAsync(
            message.OriginServiceId, chunkStreams, sinceSequence: null, untilSequence: null, settle,
            cancellationToken).ConfigureAwait(false)
          ?? await coordinator.ComputeStreamDigestsAsync(message.OriginServiceId, types, settle, cancellationToken).ConfigureAwait(false);
    }
    var localByBucket = local.ToDictionary(d => (d.TenantScope, d.EventType, d.StreamId));
    // #3054: a stream the origin named as one it cannot compare is compared by neither side: recorded once, left out here.
    message = await _recordUncomparableAsync(coordinator, message, localByBucket, cancellationToken).ConfigureAwait(false);
    // #2927: what this service holds of a stream at or below a cut the origin could not carry is compared by neither side.
    var cutPrefix = await _cutPrefixAsync(coordinator, message, chunkStreams, settle, cancellationToken).ConfigureAwait(false);
    _leaveOut(localByBucket, cutPrefix?.Placed, typeLevel: false);
    // #2102: a windowed fold counts an event by its origin sequence, and one held without it reads as missing. The
    // disagreeing streams' sequence-less events are folded (bounded by the chunk, and paid only when a bucket disagrees)
    // and placed by identity: they complete the window, bound it, or leave it undecided.
    var heldByBucket = message.ComputedThrough is null
      ? []
      : await _unsequencedByBucketAsync(coordinator, message, localByBucket, settle, cancellationToken).ConfigureAwait(false);
    _leaveOut(heldByBucket, cutPrefix?.Unplaced, typeLevel: false);

    // Convergence bounding: the ledger suppresses re-reports of unchanged divergence inside the
    // cooldown and backs off repair re-requests per bucket — a persistent divergence (origin
    // down, damaged bucket) must trickle, not storm. Unregistered ledger (bare tests) degrades
    // to per-call state: everything reports once per manifest, still batched and still directed.
    // Prefer a durable ledger. The in-memory one is per-process and dies on restart, which is
    // sound only while restarts are rare — and here the report storm is what CAUSES the restarts,
    // so every boot cleared the state that would have suppressed it. It is also per-replica, so
    // each pod reported the same divergence independently.
    var ledger = IntegrityRepairSupport.ResolveLedger(services);
    var cooldown = TimeSpan.FromMinutes(options.DivergenceReportCooldownMinutes);
    var backoff = TimeSpan.FromSeconds(options.RepairRequestBackoffSeconds);
    var now = DateTimeOffset.UtcNow;
    var metrics = services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    var repairBudget = options.MaxAutoRepairRequestsPerAudit;
    var repairBatches = new Dictionary<(string? TenantScope, string EventType), List<(Guid Stream, Guid? Missing)>>();
    var divergenceTallies = new Dictionary<(string? TenantScope, string EventType), DivergenceTally>();
    var reportCap = Math.Max(1, options.MaxDivergenceReportsPerManifest);
    var reportsPublished = 0;
    var divergentSeen = 0;

    // PASS 1 — pure memory: classify every bucket. The ledger is then consulted in THREE batch
    // round trips (healed / report / repair) instead of up to two PER BUCKET. The per-bucket
    // consult made each chunk's comparison seconds long — slower than manifests arrive — and
    // every waiting manifest held its deserialized payload behind the compare gate until the
    // process died (observed live, fleet-wide).
    var healedKeys = new List<IntegrityRepairLedger.DivergenceKey>();
    var undecidedKeys = new List<IntegrityRepairLedger.DivergenceKey>();
    var heldUndecided = new List<StreamDigest>();
    var matchedBuckets = new List<StreamDigest>();
    var divergent = new List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>();
    // #3035: a whole-history answer compares this service's stored digests, which fold each placed child under its legacy id.
    var placements = await IntegrityPlacementExplanation.ForAsync(services, message, localByBucket, cancellationToken).ConfigureAwait(false);
    foreach (var origin in message.Digests) {
      var bucket = (origin.TenantScope, origin.EventType, origin.StreamId);
      localByBucket.TryGetValue(bucket, out var placed);
      heldByBucket.TryGetValue(bucket, out var sequenceless);
      var placement = IntegrityDigestMath.PlaceHeld(origin, placed, sequenceless);
      var mine = placement.Held;
      var key = new IntegrityRepairLedger.DivergenceKey(message.OriginServiceId, origin.TenantScope, origin.EventType, origin.StreamId);
      if (placement.Verdict == HeldWindowVerdict.Matches || placements.Explains(origin, mine)) {
        // provably complete — a later divergence is a fresh incident.
        healedKeys.Add(key);
        matchedBuckets.Add(origin);
        continue;
      }
      if (exclusions.Pending.Contains(new IntegrityBucket(origin.TenantScope, origin.EventType, origin.StreamId))) {
        // #2588: an excluded event the origin has not placed yet may be the difference: undecided, never repaired.
        undecidedKeys.Add(key);
        continue;
      }
      if (!message.Recomputed && IntegrityDigestMath.IsInsideSettle(origin.UpdatedAt, mine?.UpdatedAt, settle)) {
        continue;   // the bucket changed inside the settle window — in-flight, not divergence.
      }
      if (placement.Verdict == HeldWindowVerdict.Undecided) {
        // #2102: the window cannot confirm a deficit, so none is kept. #2929: the stream's whole history decides it.
        undecidedKeys.Add(key);
        heldUndecided.Add(origin);
        continue;
      }

      // #80-C taxonomy — only a DEFICIT is repairable. Equal counts with differing folds mean the
      // consumer holds the same NUMBER of events with different IDENTITY: redelivery re-ships what
      // it already has, dedup drops it, the fold never moves — a repair loop that can never
      // converge (observed live as an unbounded redelivery storm). A local SURPLUS cannot be fixed
      // by asking the origin for more, and local history is never auto-deleted on a remote's
      // say-so. Both alarm; neither repairs.
      var localCount = mine?.EventCount ?? 0;
      // #2865: one event more than the origin, and the digests differ by exactly one slot's lanes: a key this lane counts
      // twice (two equal slots cancel), its carried copy and a newer one stored before carried keys were recorded (989).
      // The store recognizes it and counts it once; any other shape is left to the taxonomy below.
      if (localCount == origin.EventCount + 1
          && await coordinator.IntegrityResolveDoubleCountedSlotAsync(message.OriginServiceId, origin.TenantScope,
               origin.EventType, origin.StreamId, origin.DigestLo ^ mine!.DigestLo, origin.DigestHi ^ mine.DigestHi, now,
               cancellationToken).ConfigureAwait(false)) {
        healedKeys.Add(key);
        LogDoubleCountedSlotResolved(logger, origin.StreamId, origin.EventType, message.OriginServiceName);
        continue;
      }
      var isDeficit = localCount < origin.EventCount;
      var reason = (isDeficit, localCount == origin.EventCount) switch {
        (true, _) => "deficit",
        (false, true) => IDENTITY_MISMATCH,
        _ => "local_extra",
      };
      divergent.Add((origin, mine, isDeficit, reason));
    }

    placements.Record(services, logger, message);
    if (message.ComputedThrough is null && !message.Recomputed) {
      // #2979: a table-level compare matched the origin's stored bucket with this service's: a bucket holding events the
      // origin answered unknown is proven, for verified placement.
      await VerifiedPlacementSettlement.RecordProofsAsync(services, message, matchedBuckets, logger, cancellationToken).ConfigureAwait(false);
    }

    // #2259: a re-check also heals a divergent bucket whose fold matches once the events stored inside the settle window
    // are counted. A repair answer stores the missing events now, so the settled fold leaves out exactly what the answer
    // brought, and the healed bucket read as short until the window passed.
    if (message.Recheck && divergent.Count > 0) {
      divergent = await _healWhatTheAnswerStoredAsync(coordinator, message, divergent, healedKeys, cancellationToken)
        .ConfigureAwait(false);
      // #2722: and one whose stored whole-stream digest equals the origin's digest of the answered window.
      divergent = await _healByStoredWholeStreamAsync(coordinator, message, divergent, healedKeys, cancellationToken)
        .ConfigureAwait(false);
    }

    // #2115: the rows this comparison removed, which a re-check's answer counts (a ledger that cannot say what it removed
    // counts nothing, never a guess).
    var rowsCleared = absentHealed;
    if (message.ComputedThrough is not null) {
      // #2815: a windowed re-check proves its buckets over its slice only; the store heals the rows the slice covers and
      // moves the rest on, by each row's own window. A store that cannot is left the heals below, as before. #2861: so
      // does a windowed audit: a bucket that matches in one window says nothing of a gap the row holds in another.
      var (proven, byStore) = await _proveRecheckWindowAsync(services, coordinator, answered, healedKeys, Compares, cancellationToken)
        .ConfigureAwait(false);
      rowsCleared += proven;
      if (byStore) {
        healedKeys.Clear();
      }
    }
    if (undecidedKeys.Count > 0) {
      // Forgotten without a heal age: the bucket did not heal, it stopped being a confirmed deficit. Only the number of
      // rows removed is read back, for the re-check's count. #2861: a window that cannot decide a bucket forgets only a
      // row recorded inside it (the store judges each row's window); a store that cannot forgets the keys as before.
      var forgotten = message.ComputedThrough is long undecidedThrough
        ? await coordinator.IntegrityForgetUndecidedWithinWindowAsync(
            message.OriginServiceId, message.SinceSequence ?? 0, undecidedThrough, undecidedKeys, cancellationToken)
          .ConfigureAwait(false)
        : null;
      rowsCleared += forgotten?.Count
        ?? (await ledger.MarkHealedBatchWithAgesAsync(undecidedKeys, cancellationToken).ConfigureAwait(false)).Count;
      metrics?.UnplacedBuckets.Add(undecidedKeys.Count,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
      LogUnplacedBuckets(logger, undecidedKeys.Count, message.OriginServiceName);
    }
    if (heldUndecided.Count > 0) {
      // #2929: a bucket the window left undecided by events held without the origin's sequence is decided by its stream's
      // whole history, asked for now, so a real gap below it is found without waiting for the position fill.
      await _askWholeStreamsAsync(services, options, message, heldUndecided, cancellationToken).ConfigureAwait(false);
    }
    if (healedKeys.Count > 0) {
      // The heal's own delete reports each bucket's first-sighting age — per-stream
      // time-to-reconcile, measured by destroying the row that carried the clock.
      var healAges = await ledger.MarkHealedBatchWithAgesAsync(healedKeys, cancellationToken).ConfigureAwait(false);
      foreach (var age in healAges) {
        metrics?.BucketHealSeconds.Record(age);
      }
      rowsCleared += healAges.Count;
    }
    if (message.Recheck) {
      metrics?.LedgerRowsRecheckCleared.Add(rowsCleared,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
    }
    // #1792: with the paced drain dispatching, a ledger row IS a queued repair, so the caps have to
    // bound which deficits get a row. Runs after the heals, so the backlog it reads is current.
    if (options.RepairDrainEnabled && options.RepairMode == IntegrityRepairMode.AutoRepairCapped) {
      divergent = await _admitToRepairDrainAsync(coordinator, options, message, divergent, metrics, cancellationToken)
        .ConfigureAwait(false);
    }
    divergent = await _recordSettledIdentityDifferencesAsync(coordinator, message, divergent, now, cancellationToken)
      .ConfigureAwait(false);
    var observations = new IntegrityReportObservation[divergent.Count];
    for (var i = 0; i < divergent.Count; i++) {
      // #1842: the kind rides the report, because the ledger row cannot derive it (its digest halves are
      // hashes, not counts) and the paced drain claims only the rows a redelivery can repair.
      var (origin, mine, isDeficit, _) = divergent[i];
      // #2030: the size rides too, so a deficit that grew resets the repair ladder and an origin that moved on does not.
      observations[i] = new IntegrityReportObservation(
        new IntegrityRepairLedger.DivergenceKey(message.OriginServiceId, origin.TenantScope, origin.EventType, origin.StreamId),
        origin.DigestLo, origin.DigestHi, mine?.DigestLo ?? 0, mine?.DigestHi ?? 0, isDeficit,
        origin.EventCount - (mine?.EventCount ?? 0));
    }
    var reportFlags = divergent.Count > 0
      ? await ledger.TryBeginReportBatchAsync(observations, now, cooldown, cancellationToken).ConfigureAwait(false)
      : [];
    // #2365: the deficits a redelivery answer had filled, short again: one turn of the resync loop each, counted once per
    // answer by the ledger.
    var shortAgainKeys = new List<IntegrityRepairLedger.DivergenceKey>();
    for (var i = 0; i < divergent.Count; i++) {
      if (divergent[i].IsDeficit) {
        shortAgainKeys.Add(observations[i].Key);
      }
    }
    if (shortAgainKeys.Count > 0) {
      metrics?.RedeliveredThenReaped.Add(
        await coordinator.IntegrityCountShortAfterAnswerAsync(message.OriginServiceId, shortAgainKeys, now, cancellationToken)
          .ConfigureAwait(false));
    }
    // Repair eligibility batches only the DEFICITS, in manifest order, with the budget enforced
    // INSIDE the batch — past the cap keys are not consulted, so no attempt budget is burned on
    // grants that would be discarded.
    var deficitIndexes = new List<int>();
    for (var i = 0; i < divergent.Count; i++) {
      if (divergent[i].IsDeficit) {
        deficitIndexes.Add(i);
      }
    }
    // Paced-drain mode (the default): the compare is DISCOVERY-ONLY — deficits are recorded
    // (reports above) and their compared window stamped for the drain worker, which dispatches
    // continuously at an adaptive rate instead of bursting the budget at the audit tick. The
    // legacy burst path remains behind RepairDrainEnabled=false for engines without a
    // drain-capable coordinator.
    if (options.RepairDrainEnabled && deficitIndexes.Count > 0) {
      var stampKeys = deficitIndexes.ConvertAll(i => observations[i].Key);
      // #2103: the one event each deficit is missing, when the id lanes name it, so the drain asks for that event only.
      // #2861: recorded before the stamp, which keeps it only on a row whose window is this comparison's.
      await coordinator.IntegrityRecordMissingEventsAsync(
        message.OriginServiceId, stampKeys,
        deficitIndexes.ConvertAll(i => IntegrityDigestMath.SingleMissingEventId(divergent[i].Origin, divergent[i].Mine)),
        cancellationToken).ConfigureAwait(false);
      if (message.ComputedThrough is long stampUntil) {
        // #2861: with the origin's digest of the window and each deficit, which the row keeps per window it joins, and
        // the report's instant, which tells a row this comparison recorded from a whole-history one.
        await coordinator.IntegrityStampRepairWindowDigestsAsync(
          message.OriginServiceId, deficitIndexes.ConvertAll(i => observations[i]), message.SinceSequence ?? 0, stampUntil,
          now, cancellationToken).ConfigureAwait(false);
      }
      // #2365: and the trace of this comparison, so the drain's request starts in it. Nothing to record with no span.
      if (IntegrityTracing.CurrentTraceParent is { } traceParent) {
        await coordinator.IntegrityRecordTraceAsync(
          message.OriginServiceId, stampKeys, new IntegrityTraceLink(message.RequestId, traceParent), cancellationToken)
          .ConfigureAwait(false);
      }
    }
    // #2115: a re-check's answer is a compare, never a repair request.
    var repairEligible = options.RepairMode == IntegrityRepairMode.AutoRepairCapped && repairBudget > 0
      && !options.RepairDrainEnabled && !message.Recheck;
    IReadOnlyList<bool> repairFlags = [];
    if (repairEligible && deficitIndexes.Count > 0) {
      var deficitKeys = deficitIndexes.ConvertAll(i => observations[i].Key);
      repairFlags = await ledger.TryBeginRepairBatchAsync(
        deficitKeys, now, backoff, options.MaxRepairAttemptsPerBucket, repairBudget, cancellationToken).ConfigureAwait(false);
    }
    var deficitFlagByIndex = new Dictionary<int, bool>();
    for (var d = 0; d < deficitIndexes.Count; d++) {
      deficitFlagByIndex[deficitIndexes[d]] = d < repairFlags.Count && repairFlags[d];
    }

    // PASS 2 — apply the batched decisions: metrics, repair batching, tallies, capped publishes.
    for (var i = 0; i < divergent.Count; i++) {
      var (origin, mine, _, reason) = divergent[i];
      metrics?.DivergencesDetected.Add(1,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName),
        new KeyValuePair<string, object?>("event_type", origin.EventType),
        new KeyValuePair<string, object?>("reason", reason));
      var shouldReport = i < reportFlags.Count && reportFlags[i];
      var autoRepair = deficitFlagByIndex.TryGetValue(i, out var granted) && granted;
      if (autoRepair) {
        metrics?.RepairsRequested.Add(1,
          new KeyValuePair<string, object?>("source", "audit"),
          new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
        if (!repairBatches.TryGetValue((origin.TenantScope, origin.EventType), out var streams)) {
          repairBatches[(origin.TenantScope, origin.EventType)] = streams = [];
        }
        streams.Add((origin.StreamId, IntegrityDigestMath.SingleMissingEventId(origin, mine)));
      }
      if (!shouldReport) {
        continue;   // same unhealed divergence inside the cooldown — cadence, not news.
      }

      // Each report is a durable outbox write. Past the cap we stop publishing and only count:
      // a manifest carries up to MaxDigestsPerManifest buckets, and issuing that many sequential
      // writes inside one handler starved the HTTP pipeline until liveness failed and the pod was
      // killed. Nothing is lost — the ledger keeps these unhealed, so the next comparison
      // re-offers whatever is still divergent and a real problem still converges.
      divergentSeen++;

      // Aggregate rather than log per stream. One line per (tenant, type) carrying a count and a
      // sample is what an operator can actually act on; hundreds of near-identical lines bury the
      // signal and cost real work on the same thread that owes the liveness probe an answer.
      //
      // This runs for EVERY divergent bucket, before the publish gate. It used to sit after it,
      // which meant a capped report also lost its line in the tally — so the aggregate under-counted
      // exactly when there was most to report, and switching publishing off would have silenced the
      // operator-facing log entirely rather than only the durable writes.
      if (!divergenceTallies.TryGetValue((origin.TenantScope, origin.EventType), out var tally)) {
        tally = new DivergenceTally { SampleStreamId = origin.StreamId };
        divergenceTallies[(origin.TenantScope, origin.EventType)] = tally;
      }
      tally.Count++;
      tally.OriginTotal += origin.EventCount;
      tally.LocalTotal += mine?.EventCount ?? 0;
      tally.AnyAutoRepair |= autoRepair;

      // The ledger row IS the durable record of this divergence, and it surfaces as a gauge that
      // falls when the bucket heals. Publishing is opt-in because nothing consumes these events and
      // each one mints its own stream — see StreamIntegrityOptions.PublishReportEvents.
      if (!options.PublishReportEvents || reportsPublished >= reportCap) {
        continue;
      }
      reportsPublished++;
      await dispatcher.PublishAsync(new IntegrityDivergenceDetected {
        ReportStreamId = TrackedGuid.New().Value,
        OriginServiceId = message.OriginServiceId,
        OriginServiceName = message.OriginServiceName,
        TenantScope = origin.TenantScope,
        EventType = origin.EventType,
        AuditedStreamId = origin.StreamId,
        OriginCount = origin.EventCount,
        LocalCount = mine?.EventCount ?? 0,
        AutoRepairRequested = autoRepair,
      }).ConfigureAwait(false);
    }

    foreach (var ((tenantScope, eventType), tally) in divergenceTallies) {
      LogDivergence(logger, eventType, tenantScope, tally.Count, tally.SampleStreamId,
        message.OriginServiceName, tally.OriginTotal, tally.LocalTotal, tally.AnyAutoRepair);
    }
    // Only a CAP warrants the warning. With publishing disabled (the production default),
    // reportsPublished is always 0 and "N divergent, 0 reported" would fire on every comparison
    // that found anything — reading as data loss when the ledger row was written and the repair
    // went out. Disabled-by-choice is not truncation.
    if (options.PublishReportEvents && divergentSeen > reportsPublished) {
      LogDivergenceReportsCapped(logger, message.OriginServiceName, divergentSeen, reportsPublished);
    }

    // One directed request per divergent (tenant, type) — per-stream commands multiplied every
    // storm by the stream count for no selection benefit (the origin's WHERE takes a stream set).
    // #2103: a stream whose one missing event is named asks for that event; an id list narrows a request to its ids,
    // so those streams go in their own requests (at most MAX_NAMED_EVENTS_PER_REQUEST each) and the rest ask whole.
    foreach (var ((tenantScope, eventType), streams) in repairBatches) {
      foreach (var page in streams.Where(s => s.Missing is not null).Chunk(MAX_NAMED_EVENTS_PER_REQUEST)) {
        await _sendRepairRequestAsync(services, options, message, tenantScope, eventType,
          [.. page.Select(p => p.Stream)], [.. page.Select(p => p.Missing!.Value)], cancellationToken).ConfigureAwait(false);
      }
      var whole = streams.Where(s => s.Missing is null).Select(s => s.Stream).ToList();
      if (whole.Count > 0) {
        await _sendRepairRequestAsync(services, options, message, tenantScope, eventType, whole, null, cancellationToken)
          .ConfigureAwait(false);
      }
    }

    // #80-B cursor-following: a non-null resume cursor means this window has MORE stream pages.
    // Without following, a lane wider than one page only ever audited its first
    // MaxDigestsPerManifest streams — the rest was never compared, never repaired, and the seal
    // never certified the window (the type-level seal rule requires a null cursor).
    // #2225: a follow-up page asks for every type the walk started with; a type absent from this page may fill the next.
    await _followResumeCursorAsync(services, options, message, _walkTypes(message, types), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// #2225: the types a follow-up page of a stream-level walk asks for: every type the walk started with, as the origin
  /// echoed them, so a type with no streams on one page stays in the walk; the page's own types from an origin that
  /// echoes none.
  /// </summary>
  private static List<string> _walkTypes(IntegrityManifest message, List<string> pageTypes) =>
    message.RequestedEventTypes is { Count: > 0 } walk ? [.. walk] : pageTypes;

  /// <summary>
  /// #2259: folds a re-check's divergent buckets again counting the events stored inside the settle window, and moves
  /// each one that now matches its origin's digest to <paramref name="healedKeys"/>. The settle window exists for events
  /// still in flight from the origin; it judges by the local arrival time, so it also leaves out the events a repair
  /// answer just stored, which is exactly what a re-check of an answered bucket has to see. Only a fold EQUAL to the
  /// origin's closes a row: an event in flight the origin has not yet settled makes the fold differ and the bucket stays
  /// as the settled fold read it. An engine that cannot fold the chunk leaves every bucket as it was.
  /// </summary>
  /// <returns>The divergences still to record, in manifest order.</returns>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:ManifestReceptor_ARecheckAnswer_HealsABucketWhoseAnsweredEventIsInsideTheSettleWindowAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:ManifestReceptor_ARecheckAnswer_KeepsTheRow_WhenEvenWhatTheAnswerStoredDoesNotMatchAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:ManifestReceptor_ARecheckAnswer_KeepsTheRow_WhenTheUnsettledFoldHasNoRowForTheBucketAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:ManifestReceptor_ARecheckAnswer_OnAnEngineThatCannotFoldTheChunk_KeepsTheRowAsync</tests>
  private static async Task<List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>> _healWhatTheAnswerStoredAsync(
      IWorkCoordinator coordinator, IntegrityManifest message,
      List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)> divergent,
      List<IntegrityRepairLedger.DivergenceKey> healedKeys, CancellationToken cancellationToken) {
    var streams = divergent.Select(d => d.Origin.StreamId).Distinct().ToList();
    // The same range the settled fold covered: the manifest's window, or the whole history.
    var windowed = message.ComputedThrough is not null;
    var unsettled = await coordinator.ComputeStreamDigestsForChunkAsync(
      message.OriginServiceId, streams, windowed ? message.SinceSequence ?? 0 : null, message.ComputedThrough, TimeSpan.Zero,
      cancellationToken).ConfigureAwait(false);
    if (unsettled is null) {
      return divergent;
    }
    var byBucket = unsettled.ToDictionary(d => (d.TenantScope, d.EventType, d.StreamId));
    var still = new List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>(divergent.Count);
    foreach (var entry in divergent) {
      var origin = entry.Origin;
      byBucket.TryGetValue((origin.TenantScope, origin.EventType, origin.StreamId), out var held);
      if (IntegrityDigestMath.PlaceHeld(origin, held, null).Verdict == HeldWindowVerdict.Matches) {
        healedKeys.Add(new IntegrityRepairLedger.DivergenceKey(message.OriginServiceId, origin.TenantScope, origin.EventType, origin.StreamId));
      } else {
        still.Add(entry);
      }
    }
    return still;
  }

  /// <summary>
  /// #2722: moves each re-check divergence whose STORED whole-stream digest equals the origin's digest of the answered
  /// window to <paramref name="healedKeys"/> (<see cref="IWorkCoordinator.IntegrityStoredDigestsMatchAsync"/>). A stream
  /// this service archived keeps its digest but not its events, so the fold of a window over the stored events reads short
  /// for good, and no repair can change it: the archived stream refuses every redelivered event. Equal digests mean this
  /// service holds exactly the window's events, so the window has nothing missing, whatever window the row carries. An
  /// engine that cannot read the stored digests, or an answer that does not line up with the buckets, proves nothing.
  /// </summary>
  /// <returns>The divergences still to record, in manifest order.</returns>
  /// <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.ArchivedStreams.cs</tests>
  private static async Task<List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>> _healByStoredWholeStreamAsync(
      IWorkCoordinator coordinator, IntegrityManifest message,
      List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)> divergent,
      List<IntegrityRepairLedger.DivergenceKey> healedKeys, CancellationToken cancellationToken) {
    if (divergent.Count == 0) {
      return divergent;
    }
    var flags = await coordinator.IntegrityStoredDigestsMatchAsync(
      message.OriginServiceId, divergent.ConvertAll(d => d.Origin), cancellationToken).ConfigureAwait(false);
    if (flags is null || flags.Count != divergent.Count) {
      return divergent;
    }
    var still = new List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>(divergent.Count);
    for (var i = 0; i < divergent.Count; i++) {
      var origin = divergent[i].Origin;
      if (flags[i]) {
        healedKeys.Add(new IntegrityRepairLedger.DivergenceKey(message.OriginServiceId, origin.TenantScope, origin.EventType, origin.StreamId));
      } else {
        still.Add(divergent[i]);
      }
    }
    return still;
  }

  /// <summary>
  /// #1792: decides which deficit buckets this comparison may add to the paced repair drain's ledger.
  /// A bucket the ledger already tracks is always admitted (its row is refreshed, the backlog does not
  /// grow). A NEW bucket is admitted while the drain has free room, the backlog below
  /// <see cref="StreamIntegrityOptions.MaxRepairDrainBacklog"/>, and (#2931) this comparison has added fewer than
  /// <see cref="StreamIntegrityOptions.MaxRepairDrainAdmissionsPerComparison"/>; a fixed 25 kept an idle drain idle.
  /// Everything else is deferred: nothing is
  /// written for it, it stays divergent, and a later audit re-detects it. Non-deficit divergences are
  /// never repaired, so they pass through untouched. Without a backlog reading (an engine that cannot
  /// probe, or a failed probe) the per-comparison cap alone applies, and every key counts as new.
  /// </summary>
  /// <returns>The divergences to record, in manifest order, with the deferred deficits removed.</returns>
  /// <docs>resilience/stream-integrity#repair-caps</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestDrainAdmissionTests.cs</tests>
  private async Task<List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>> _admitToRepairDrainAsync(
      IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)> divergent,
      Whizbang.Core.Observability.StreamIntegrityMetrics? metrics, CancellationToken cancellationToken) {
    var deficitKeys = divergent
      .Where(e => e.IsDeficit)
      .Select(e => new IntegrityRepairLedger.DivergenceKey(
        message.OriginServiceId, e.Origin.TenantScope, e.Origin.EventType, e.Origin.StreamId))
      .ToList();
    if (deficitKeys.Count == 0) {
      return divergent;
    }

    var backlogCap = options.MaxRepairDrainBacklog;
    var probe = await coordinator.IntegrityProbeRepairBacklogAsync(
      message.OriginServiceId, deficitKeys, backlogCap, cancellationToken).ConfigureAwait(false);
    if (probe is not null && probe.Tracked.Count != deficitKeys.Count) {
      probe = null;   // an answer that does not line up with the keys cannot be trusted per key.
    }
    var headroom = probe is null ? long.MaxValue : Math.Max(0L, backlogCap - probe.Backlog);
    // #2931: admission follows the drain's free room; the ceiling only bounds one comparison's share of it.
    var perComparison = Math.Max(0, options.MaxRepairDrainAdmissionsPerComparison);

    var (admitted, byCap, byBacklog) = _partitionForDrain(divergent, probe?.Tracked, headroom, perComparison);
    // Deferring the repair does not make the divergence any less detected.
    foreach (var (origin, _, _, reason) in divergent.Except(admitted)) {
      metrics?.DivergencesDetected.Add(1,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName),
        new KeyValuePair<string, object?>("event_type", origin.EventType),
        new KeyValuePair<string, object?>("reason", reason));
    }

    if (byCap + byBacklog > 0) {
      LogRepairAdmissionDeferred(logger, byCap + byBacklog, message.OriginServiceName, byCap, perComparison, byBacklog,
        probe is null ? "unknown" : $"{probe.Backlog} of {backlogCap}");
      metrics?.RepairsDeferred.Add(byCap,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName),
        new KeyValuePair<string, object?>(IntegrityManifestTags.DEFERRAL_REASON, "per_audit_cap"));
      metrics?.RepairsDeferred.Add(byBacklog,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName),
        new KeyValuePair<string, object?>(IntegrityManifestTags.DEFERRAL_REASON, "backlog_cap"));
    }
    return admitted;
  }

  /// <summary>
  /// The admission rule itself, kept free of I/O: walks the divergences in manifest order and keeps
  /// every non-deficit, every tracked deficit (<paramref name="tracked"/> answers deficit i; null =
  /// none known), and new deficits while fewer than <paramref name="perComparison"/> have been kept
  /// and fewer than <paramref name="headroom"/>. Each deferral is attributed to the backlog bound when
  /// the headroom is spent, else to the per-comparison cap.
  /// </summary>
  private static (List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)> Admitted, int ByCap, int ByBacklog) _partitionForDrain(
      List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)> divergent,
      IReadOnlyList<bool>? tracked, long headroom, int perComparison) {
    var admitted = new List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>(divergent.Count);
    var admittedNew = 0;
    var byCap = 0;
    var byBacklog = 0;
    var deficitIndex = 0;
    foreach (var entry in divergent) {
      var keep = true;
      if (entry.IsDeficit) {
        keep = tracked?[deficitIndex] == true;
        deficitIndex++;
      }
      if (!keep && admittedNew < headroom && admittedNew < perComparison) {
        admittedNew++;
        keep = true;
      }
      if (keep) {
        admitted.Add(entry);
      } else if (admittedNew >= headroom) {
        byBacklog++;
      } else {
        byCap++;
      }
    }
    return (admitted, byCap, byBacklog);
  }

  /// <summary>
  /// Per-(origin, window) pages followed in the current audit burst. In-memory and per-process on
  /// purpose: the bound protects THIS replica's compare budget, a restart merely re-follows a few
  /// pages, and carrying a page counter on the wire would hand old peers a field they never echo —
  /// an unbounded chain, the exact failure the bound exists to stop. Entries expire by
  /// timestamp (a fresh audit round restarts the budget), complete windows remove theirs, and a drill-down removes its
  /// window's (#2211: a new walk gets a fresh budget). Where a walk stopped at the budget is kept in the store instead
  /// (IWorkCoordinator.IntegritySaveDrillCursorAsync), so the next audit resumes there on any replica. #2992: each entry
  /// also holds the answers the walk already followed or stopped at, so the chunks of one answer spend one page.
  /// </summary>
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Origin, long Since, long Until), FollowedWalk> _pagesFollowed = new();

  /// <summary>Serializes the read and write of one <see cref="_pagesFollowed"/> entry, so two chunks of one answer cannot
  /// both find it unhandled.</summary>
  private static readonly Lock _pagesFollowedGate = new();

  /// <summary>
  /// #2992: one walk of a window in the current audit burst: the pages it followed, when it last followed one, and the
  /// answers it already handled, each by its request id (null from an origin that predates #2365) and resume cursor. Every
  /// chunk of a multi-chunk answer carries both, so the walk follows the cursor from the first chunk only.
  /// </summary>
  private sealed record FollowedWalk(int Pages, DateTimeOffset Last, ImmutableHashSet<(Guid? RequestId, Guid Cursor)> Answers);

  /// <summary>
  /// Per-(origin, type) drill-down recency for the rotation fairness in the type-level handler.
  /// In-memory and per-process like <see cref="_pagesFollowed"/>: the bound being protected is
  /// THIS replica's selection fairness, and a restart merely resets the rotation.
  /// </summary>
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Origin, string EventType), DateTimeOffset> _lastDrilled = new();

  /// <summary>
  /// Per-(origin, stream) time of the last whole-stream ask (#2929). In-memory and per-process, as <see cref="_lastDrilled"/>:
  /// it bounds the asks to one per stream per audit interval, whatever the origin answers (an origin that predates the
  /// ask answers the capped window, which leaves the bucket undecided again), and a restart merely asks once more.
  /// </summary>
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Origin, Guid Stream), DateTimeOffset> _wholeStreamsAsked = new();

  /// <summary>
  /// #2929: asks the origin for the whole history of each stream a windowed comparison left undecided because this service
  /// holds some of its events without the origin's sequence. Every such event counts in every window, so no window can
  /// tell a genuine gap from them; the stream's whole history can: its answer is compared with every event held here,
  /// placed or not, and a stream short of the origin's is a deficit, recorded and repaired as any other. One ask per
  /// comparison, for the streams not asked about within the audit interval; directed or not at all, as every integrity
  /// request. A re-check's answer asks nothing: the ledger re-check owns what it compares.
  /// </summary>
  /// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceUndecidedBucketMissingEventTests.cs:AnEventMissingFromABucketTheWindowCannotDecide_IsEventuallyAskedForAndStoredAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.WholeStreams.cs</tests>
  private async Task _askWholeStreamsAsync(
      IServiceProvider services, StreamIntegrityOptions options, IntegrityManifest message, List<StreamDigest> undecided,
      CancellationToken cancellationToken) {
    if (message.Recheck) {
      return;
    }
    var now = _clock(services).GetUtcNow();
    var interval = TimeSpan.FromMinutes(Math.Max(1, options.AuditIntervalMinutes));
    var due = undecided
      .Where(d => !_wholeStreamsAsked.TryGetValue((message.OriginServiceId, d.StreamId), out var at) || now - at >= interval)
      .ToList();
    var sender = _resolveSender(services, options);
    var originRequestTopic = services.GetService<IntegrityGapTracker>()?.GetRequestTopic(message.OriginServiceId);
    if (due.Count == 0 || sender is null || string.IsNullOrEmpty(originRequestTopic)) {
      return;
    }
    var (transport, serializer, _, requester, topic) = sender;
    if (_wholeStreamsAsked.Count > 4096) {
      _wholeStreamsAsked.Clear();   // the bound is a pace, not state: a cleared entry only lets one stream be asked again.
    }
    foreach (var d in due) {
      _wholeStreamsAsked[(message.OriginServiceId, d.StreamId)] = now;
    }
    var types = due.Select(d => d.EventType).Distinct(StringComparer.Ordinal).ToList();
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new RequestIntegrityManifest {
      RequestId = TrackedGuid.New(),
      TraceParent = IntegrityTracing.CurrentTraceParent,
      RequesterService = requester,
      Topic = topic,
      EventTypes = types,
      Level = ManifestLevel.Streams,
      UseRecompute = true,
      Windowed = true,
      SinceSequence = 0,
      StreamIds = [.. due.Select(d => d.StreamId).Distinct()],
      WholeStreams = true,
      MaxDigests = options.MaxDigestsPerManifest,
      KnownOriginGeneration = message.OriginGeneration,
      RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(message.OriginServiceName, IntegrityPairSide.Consumer, types),
    }, new IntegrityWireAddress(message.OriginServiceName, originRequestTopic, null), cancellationToken).ConfigureAwait(false);
    LogWholeStreamsAsked(logger, due.Count, message.OriginServiceName);
  }

  [LoggerMessage(EventId = 89, Level = LogLevel.Debug,
    Message = "AUDIT asked '{OriginServiceName}' for the whole history of {Count} stream(s) a window left undecided by events held without its sequence (#2929)")]
  static partial void LogWholeStreamsAsked(ILogger logger, int count, string originServiceName);

  private async Task _followResumeCursorAsync(
      IServiceProvider services, StreamIntegrityOptions options, IntegrityManifest message,
      List<string> types, CancellationToken cancellationToken) {
    if (message.ComputedThrough is not long through) {
      return;   // legacy unwindowed answer — there is no window to page.
    }
    var key = (message.OriginServiceId, message.SinceSequence ?? 0, through);
    if (message.ResumeAfterStreamId is not Guid cursor) {
      _pagesFollowed.TryRemove(key, out _);   // window answered completely — budget resets.
      return;
    }
    var now = _clock(services).GetUtcNow();
    var burstWindow = TimeSpan.FromMinutes(Math.Max(1, options.AuditIntervalMinutes));
    // #2992: every chunk of a multi-chunk answer carries the same cursor; the walk follows it, or stops at the budget,
    // once per answer, and the other chunks are compared and ask nothing. The budget therefore counts distinct pages.
    if (_claimAnswer(key, (message.RequestId, cursor), now, burstWindow) is not int pages) {
      return;
    }
    if (pages >= Math.Max(0, options.MaxManifestPagesPerAudit)) {
      LogCursorFollowCapped(logger, message.OriginServiceName, pages);
      services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>()?.ManifestPagesCapped.Add(1,
        new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
      // #2211: the next drill-down of this window resumes here. Dropping the cursor restarted every audit's walk at the
      // window's first stream, so a window wider than the budget had the same leading streams compared and repaired at
      // every audit and the streams after them never. A re-check walks the window of its own rows and keeps none.
      // #2966: kept per type of the walk: the drilled types rotate, and another set of types must not resume past streams
      // it never compared.
      if (!message.Recheck) {
        await services.GetRequiredService<IWorkCoordinator>().IntegritySaveDrillCursorAsync(
          message.OriginServiceId, message.SinceSequence ?? 0, types, cursor, now, cancellationToken).ConfigureAwait(false);
      }
      return;
    }

    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var topic = IntegrityRepairSupport.ResolveRepairTopic(options, services);
    if (transport is null || serializer is null || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(topic)) {
      return;
    }
    // Directed or not at all — the same rule as the repair request and the drill-down.
    var originRequestTopic = services.GetService<IntegrityGapTracker>()?.GetRequestTopic(message.OriginServiceId);
    if (string.IsNullOrEmpty(originRequestTopic)) {
      LogCursorFollowSkippedNoOriginTopic(logger, message.OriginServiceName);
      return;
    }

    _countPageFollowed(key, now);
    services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>()?.ManifestPagesFollowed.Add(1,
      new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new RequestIntegrityManifest {
      // #2365: a follow-up ask carries the comparison's trace link, so its answer joins the same trace.
      RequestId = TrackedGuid.New(),
      TraceParent = IntegrityTracing.CurrentTraceParent,
      RequesterService = requester,
      Topic = topic,
      EventTypes = types,
      Level = ManifestLevel.Streams,
      UseRecompute = message.Recomputed,
      // The follow-up stays inside the SAME window (a shifted window compares incomparable
      // folds), resuming exactly where the origin's answer stopped.
      Windowed = true,
      SinceSequence = message.SinceSequence ?? 0,
      UntilSequence = through,
      MaxDigests = options.MaxDigestsPerManifest,
      ResumeAfterStreamId = cursor,
      // #2115: the rest of a re-check's window is a re-check too.
      Recheck = message.Recheck,
      // #3034: the pages of one walk compare one way.
      CountsArchivedHistory = message.CountsArchivedHistory,
      // #2262: the answer passed the generation guard, so its generation is the one recorded.
      KnownOriginGeneration = message.OriginGeneration,
      RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(message.OriginServiceName, IntegrityPairSide.Consumer, types),
    }, new IntegrityWireAddress(message.OriginServiceName, originRequestTopic, null), cancellationToken).ConfigureAwait(false);
    LogCursorFollowed(logger, pages + 1, message.OriginServiceName);
  }

  /// <summary>
  /// #2992: claims an answer for its walk: the pages the walk followed so far, or null when the walk already handled this
  /// answer (another chunk of it came first). A walk idle for longer than the burst window starts over.
  /// </summary>
  private static int? _claimAnswer(
      (Guid Origin, long Since, long Until) key, (Guid? RequestId, Guid Cursor) answer, DateTimeOffset now, TimeSpan burstWindow) {
    lock (_pagesFollowedGate) {
      if (_pagesFollowed.Count > 256) {
        _pagesFollowed.Clear();   // windows advance; stale keys are waste, not state.
      }
      var walk = _pagesFollowed.TryGetValue(key, out var seen) && now - seen.Last < burstWindow
        ? seen
        : new FollowedWalk(0, now, []);
      if (walk.Answers.Contains(answer)) {
        return null;
      }
      _pagesFollowed[key] = walk with { Answers = walk.Answers.Add(answer) };
      return walk.Pages;
    }
  }

  /// <summary>#2992: counts a page followed against its walk, keeping the answers the walk handled.</summary>
  private static void _countPageFollowed((Guid Origin, long Since, long Until) key, DateTimeOffset now) {
    lock (_pagesFollowedGate) {
      var walk = _pagesFollowed.GetValueOrDefault(key, new FollowedWalk(0, now, []));
      _pagesFollowed[key] = walk with { Pages = walk.Pages + 1, Last = now };
    }
  }

  /// <summary>
  /// What a type-level comparison compares: the answer's types, the settle horizon, the buckets an exclusion leaves
  /// undecided (#2588), and (#2814) which types the origin reports, by which a quiet answer is read.
  /// </summary>
  private sealed record TypeLevelScope(
    List<string> Types, TimeSpan Settle, IReadOnlySet<IntegrityBucket> PendingExclusions, Predicate<string> OriginReports);

  /// <summary>
  /// The type-level answer: compared (and sealed, drilled into or bulk-repaired) by <see cref="_compareTypeLevelAsync"/>,
  /// then, when the origin capped the window (#2107), the audit walks on to the next window from where this one stopped,
  /// verified or not, until <see cref="StreamIntegrityOptions.MaxAuditWindowsPerAudit"/> windows have been asked for. A
  /// window that did not verify is not sealed, so the seal holds at the first such window and the next audit starts again
  /// from there; the walk only makes sure the history behind it is still compared in this audit. Continued once per
  /// answer: a multi-chunk answer arrives as several messages, and continuing from each would ask for the next window
  /// once per chunk.
  /// </summary>
  /// <remarks>
  /// #3051: the walk goes on where the store says (<see cref="IWorkCoordinator.IntegrityWalkFromAsync"/>): past every range
  /// kept beside the seal, and past a window that did not seal from where the last audit's walk stopped, so a window the
  /// seal is stuck at costs each audit one window and the rest of the budget reaches history the last audit did not. A
  /// walk that spends its budget records where it stopped; one that reaches the origin's settled head clears it.
  /// </remarks>
  /// <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.StuckSealWalk.cs</tests>
  private async Task _handleTypeLevelAsync(
      IServiceProvider services, StreamIntegrityOptions options, IntegrityManifest message, TypeLevelScope scope,
      CancellationToken cancellationToken) {
    var compared = await _compareTypeLevelAsync(services, options, message, scope, cancellationToken).ConfigureAwait(false);
    // #2865: a narrowed answer covers part of a window the walk already went on from: it never walks on itself. #3293: an
    // answer in several chunks walks on once, from the chunk that completed it.
    var whole = message.ChunkCount == 1 || compared == TypeCompared.Assembled;
    if (compared == TypeCompared.NotCompared || !whole || message.ComputedThrough is not long through
        || message.NarrowingUntil is not null) {
      return;
    }
    var coordinator = services.GetRequiredService<IWorkCoordinator>();
    if (!message.WindowCapped) {
      // #3051: the walk reached the origin's settled head; the next walk past a window that does not seal starts over.
      await coordinator.IntegrityRecordWalkStoppedAsync(message.OriginServiceId, null, cancellationToken).ConfigureAwait(false);
      return;
    }
    var window = Math.Max(1, message.WindowNumber);   // 0: the audit's first window, from an asker that never numbered it
    // #2813: the walk counts the positions it covered when the origin echoes them, so a type-rich origin's short windows
    // spend no more of the budget than the history they cover; from an origin that does not, it counts windows.
    var width = through - (message.SinceSequence ?? 0);
    long? walked = message.AuditPositionsWalked is long before ? before + width : null;
    var spent = walked is long positions
      ? positions >= (long)options.MaxAuditWindowsPerAudit * options.MaxAuditWindowSequences
      : window >= options.MaxAuditWindowsPerAudit;
    if (spent) {
      LogAuditWindowBudgetSpent(logger, message.OriginServiceName, window, through);
      // #3051: the next audit's walk past a window that does not seal goes on from here.
      await coordinator.IntegrityRecordWalkStoppedAsync(message.OriginServiceId, through, cancellationToken).ConfigureAwait(false);
      return;
    }
    // #3024: from the seal when it ended past the window: the advance took the verified history kept above it, which no
    // rewrite reached, and asking for it again would spend the walk's budget on it. #3051: past every range kept beside
    // the seal, and past a window that did not seal from where the last audit's walk stopped.
    var from = await coordinator.IntegrityWalkFromAsync(message.OriginServiceId, through, cancellationToken).ConfigureAwait(false);
    await _continueAfterCappedWindowAsync(services, options, message,
      new TypeWindowAsk(from, null, window + 1, message.Shortened ? 2 * width : null, walked), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// A1c: the type-level half of the hierarchical exchange. Compares the origin's per-(tenant,
  /// type) roll-ups against this consumer's; matching roll-ups prove EVERY stream bucket of the
  /// type complete — one comparison instead of thousands. Mismatched types escalate (capped) to a
  /// DIRECTED stream-level manifest request; reports only ever come from the stream-level compare.
  /// </summary>
  /// <summary>
  /// #2657: returns to the local lane exactly the events the origin named as received from this service, among those
  /// still stored under that origin; nothing else moves.
  /// </summary>
  /// <summary>
  /// #2943: returns to the local lane, per bucket the origin holds under this service's lane, the events this service holds
  /// under the origin that are not the origin's own, when they fold to that bucket exactly.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceLaneSplitRealShapeTests.cs</tests>
  private async Task _returnByRequesterLaneAsync(
      IntegrityManifest message, IReadOnlyList<StreamDigest> lanes, CancellationToken cancellationToken) {
    await using var scope = scopeFactory.CreateAsyncScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var moved = await coordinator.IntegrityRestoreWrittenHereByLaneAsync(
      message.OriginServiceId, message.OriginOwnEventIds ?? [], lanes, cancellationToken).ConfigureAwait(false);
    LogReturnedByRequesterLane(logger, moved, lanes.Count, message.OriginServiceName);
  }

  [LoggerMessage(EventId = 91, Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': {Moved} event(s) held under the origin that are not its own folded " +
              "to {Buckets} bucket(s) it holds under this service's lane and went back to the local lane (#2943)")]
  private static partial void LogReturnedByRequesterLane(ILogger logger, int moved, int buckets, string originServiceName);

  private async Task _returnProvenWrittenHereAsync(
      IntegrityManifest message, IReadOnlyList<Guid> proven, CancellationToken cancellationToken) {
    await using var scope = scopeFactory.CreateAsyncScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var moved = await coordinator.IntegrityRestoreProvenWrittenHereAsync(message.OriginServiceId, proven, cancellationToken)
      .ConfigureAwait(false);
    LogProvenWrittenHereReturned(logger, moved, proven.Count, message.OriginServiceName);
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "{Moved} of {Named} event(s) '{OriginServiceName}' holds as received from this service were stored here under its origin and are returned to the local lane")]
  private static partial void LogProvenWrittenHereReturned(ILogger logger, int moved, int named, string originServiceName);

  /// <summary>
  /// #3044: records the origin's answer to the stream start questions an audit ask carried, and reports, once each, the
  /// starts neither side can settle, for an operator (<c>whizbang streams settle-start</c>).
  /// </summary>
  private async Task _settleStreamStartsAsync(IntegrityManifest message, Guid requestId, CancellationToken cancellationToken) {
    await using var scope = scopeFactory.CreateAsyncScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var clock = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
    var settled = await coordinator.IntegritySettleStreamStartsAsync(
      message.OriginServiceId, requestId, message.StreamStarts, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
    foreach (var start in settled) {
      if (start.Outcome is StreamStartOutcome.NotTruncated or StreamStartOutcome.Truncated) {
        LogStreamStartSettled(logger, start.StreamId, message.OriginServiceName, start.TruncatedThrough);
      } else {
        LogStreamStartUnsettled(logger, start.StreamId, message.OriginServiceName,
          start.Outcome == StreamStartOutcome.OriginLacksItToo
            ? "the origin no longer holds its first versions and recorded no cut of them either"
            : "the origin runs a release that cannot answer the question");
      }
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity: the start of stream {StreamId} was settled by origin '{OriginServiceName}': truncated through version {TruncatedThrough} (0: not truncated, so repair resends what was lost)")]
  private static partial void LogStreamStartSettled(ILogger logger, Guid streamId, string originServiceName, long? truncatedThrough);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Integrity: the start of stream {StreamId} from origin '{OriginServiceName}' cannot be settled: {Reason}. A repair below its lowest held version is refused until an operator records the decision (whizbang streams settle-start)")]
  private static partial void LogStreamStartUnsettled(ILogger logger, Guid streamId, string originServiceName, string reason);

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The type-level compare matches each type's roll-up, applies the settle window, sorts the mismatches into bulk-backfill candidates and drill-down requests, applies the repair grant cap over the candidates, and addresses each drill-down to its origin's request topic. The stages share the mismatch set they narrow.")]
  private async Task<TypeCompared> _compareTypeLevelAsync(
      IServiceProvider services, StreamIntegrityOptions options, IntegrityManifest message, TypeLevelScope scope,
      CancellationToken cancellationToken) {
    var (types, settle, pendingExclusions, originReports) = scope;
    var coordinator = services.GetRequiredService<IWorkCoordinator>();
    var windowed = message.ComputedThrough is not null;
    if (message.NothingSettledAbove) {
      // #2349: the origin had nothing settled at or above the window's start, so there is nothing to fold or compare. When
      // the window started at or below the seal, the whole window above the seal matched: remember it, so the next audit
      // skips the ask while nothing moves.
      var start = message.SinceSequence ?? 0;
      // #2961: unless the origin's checkpoints announced history at or above the start. Then the empty answer shows only
      // that nothing there is settled yet (or, from an origin before #2961, that its history there lives in an archive),
      // not that the window matches: nothing is remembered and nothing healed, so the next audit asks again.
      if ((await coordinator.GetIntegrityAnnouncedHeadAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false) ?? -1) >= start) {
        await coordinator.IntegrityRecordCompareOutcomeAsync(message.OriginServiceId, fullMatch: false, cancellationToken).ConfigureAwait(false);
        return TypeCompared.Compared;
      }
      if (start <= await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false)) {
        await coordinator.IntegrityRecordCompareOutcomeAsync(message.OriginServiceId, fullMatch: true, cancellationToken).ConfigureAwait(false);
        // #2699: everything the origin settled lies below the window's start (its watermark), at or below the seal.
        await _healTypeLanesThroughAsync(services, coordinator, message.OriginServiceId, start, cancellationToken)
          .ConfigureAwait(false);
      }
      return TypeCompared.Compared;
    }
    IReadOnlyList<StreamDigest> local;
    if (message.ComputedThrough is long windowEnd) {
      // #80-B/C: the local fold covers the manifest's EXACT window — anything else compares
      // incomparable ranges and alarms on phantoms. A quiet answer (#2107) names no type, so its window is checked
      // against everything this service consumes there.
      var windowedLocal = await coordinator.ComputeTypeDigestsWindowedAsync(
        message.OriginServiceId, message.Digests.Count == 0 ? ConsumedMessageTypes.EventTypeNames(services) : types,
        message.SinceSequence ?? 0, windowEnd, settle,
        cancellationToken).ConfigureAwait(false);
      if (windowedLocal is null) {
        LogWindowedCompareUnsupported(logger, message.OriginServiceName);
        return TypeCompared.NotCompared;
      }
      local = windowedLocal.Digests;
    } else {
      local = message.Recomputed
        ? await coordinator.ComputeTypeDigestsAsync(message.OriginServiceId, types, settle, cancellationToken).ConfigureAwait(false)
        : await _typeDigestsWithFallbackAsync(coordinator, message.OriginServiceId, types, settle, cancellationToken).ConfigureAwait(false);
    }
    var localByBucket = local.ToDictionary(d => (d.TenantScope, d.EventType, d.StreamId));
    // #2927: what this service holds at or below a cut the origin could not carry is compared by neither side.
    var cutPrefix = await _cutPrefixAsync(coordinator, message, null, settle, cancellationToken).ConfigureAwait(false);
    _leaveOut(localByBucket, cutPrefix?.Placed, typeLevel: true);
    // #2102: a windowed type fold leaves out the events held without the origin's sequence; place them by identity.
    var heldByBucket = windowed
      ? await _unsequencedByBucketAsync(coordinator, message, localByBucket, settle, cancellationToken).ConfigureAwait(false)
      : [];
    _leaveOut(heldByBucket, cutPrefix?.Unplaced, typeLevel: true);
    // #3265: the events this service cut before it knew their origin positions are carried unplaced, counted by no window
    // and no longer held in the store; read for the buckets that disagree, so a short one they could complete is searched.
    var carriedByBucket = windowed
      ? await _carriedUnplacedByBucketAsync(coordinator, message, localByBucket, settle, cancellationToken).ConfigureAwait(false)
      : [];
    // #3321: the short buckets holding events an operator excluded that the origin answered unknown. The origin can still
    // count such an event, so the search tells by digest which of them the epoch lacks.
    var excludedUnknown = windowed
      ? await _shortWithUnknownExclusionsAsync(coordinator, message, localByBucket, cancellationToken).ConfigureAwait(false)
      : [];

    var mismatched = new List<string>();
    var matched = new List<StreamDigest>();
    // #3014: the buckets that matched only with the events held without the origin's sequence counted in.
    var completedByHeld = new List<StreamDigest>();
    // #3071, #3075: the buckets whose held events cover the deficit without all of them belonging in the window.
    var heldSubsets = new List<(StreamDigest Origin, StreamDigest? Mine)>();
    // #3321: what the search found of the excluded events, for the line that says why the seal stops.
    var excludedCause = default(ExcludedCause);
    var undecided = false;
    var bulkCandidates = new List<(StreamDigest Origin, StreamDigest? Mine, long Deficit)>();
    // #3035: a whole-history answer compares this service's stored digests, which fold each placed child under its legacy id.
    var placements = await IntegrityPlacementExplanation.ForAsync(services, message, localByBucket, cancellationToken).ConfigureAwait(false);
    // #3052: each mismatched bucket with what this service holds of it, to ask whether the difference is a recorded loss.
    var mismatchedBuckets = new List<(StreamDigest Origin, StreamDigest? Mine)>();
    void mismatch(StreamDigest origin, StreamDigest? mine, bool escalates) {
      if (!mismatched.Contains(origin.EventType)) {
        mismatched.Add(origin.EventType);
      }
      mismatchedBuckets.Add((origin, mine));
      // Bulk-deficit escalation candidates (WINDOWED roll-ups only: an unwindowed count spans
      // all history and a range-unbounded backfill is the re-ship-everything storm this whole
      // subsystem exists to avoid). Only a DEFICIT escalates, same taxonomy as the stream level.
      var deficit = origin.EventCount - (mine?.EventCount ?? 0);
      if (escalates && windowed && options.BulkBackfillThresholdEvents > 0 && deficit >= options.BulkBackfillThresholdEvents) {
        bulkCandidates.Add((origin, mine, deficit));
      }
    }
    foreach (var origin in message.Digests) {
      var bucket = (origin.TenantScope, origin.EventType, origin.StreamId);
      localByBucket.TryGetValue(bucket, out var placed);
      heldByBucket.TryGetValue(bucket, out var sequenceless);
      var placement = IntegrityDigestMath.PlaceHeld(origin, placed, sequenceless);
      if (placement.Verdict == HeldWindowVerdict.Matches || placements.Explains(origin, placement.Held)) {
        matched.Add(origin);
        if (!ReferenceEquals(placement.Held, placed)) {
          completedByHeld.Add(origin);
        }
        continue;
      }
      if (pendingExclusions.Contains(new IntegrityBucket(origin.TenantScope, origin.EventType, origin.StreamId))) {
        // #2588: an excluded event the origin has not placed yet may be the difference: undecided, and the window unsealed.
        undecided = true;
        continue;
      }
      var mine = placement.Held;
      if (carriedByBucket.TryGetValue(bucket, out var carried) && (placed?.EventCount ?? 0) < origin.EventCount
          && IntegrityDigestMath.PlaceHeld(origin, placed, _withCarried(sequenceless, carried)).Verdict
            is HeldWindowVerdict.Matches or HeldWindowVerdict.Undecided) {
        // #3265: the held and carried events together cover the deficit: the search finds the subset of them the epoch
        // lacks, carried ones included, and places it by verification; a mismatch if it finds none.
        heldSubsets.Add((origin, mine));
        continue;
      }
      if (windowed && placement.Verdict == HeldWindowVerdict.Undecided && (placed?.EventCount ?? 0) < origin.EventCount) {
        // #3071, #3075: a subset of the held events may be what the window lacks; searched below, and a mismatch if not.
        heldSubsets.Add((origin, mine));
        continue;
      }
      if (!message.Recomputed && !windowed && IntegrityDigestMath.IsInsideSettle(origin.UpdatedAt, mine?.UpdatedAt, settle)) {
        continue;   // windowed folds already exclude unsettled rows on both sides.
      }
      if (excludedUnknown.Contains((origin.TenantScope ?? "", origin.EventType))) {
        // #3321: an excluded event may be what the epoch lacks; searched below, and a mismatch like any other if not.
        heldSubsets.Add((origin, mine));
        continue;
      }
      mismatch(origin, mine, escalates: true);
    }
    if (heldSubsets.Count > 0) {
      (var placedSubsets, excludedCause) = await _placeHeldSubsetsAsync(
        services, coordinator, options, message, new HeldSubsetSearch(heldSubsets, excludedUnknown, settle), cancellationToken).ConfigureAwait(false);
      foreach (var (origin, mine) in heldSubsets) {
        if (placedSubsets.Contains((origin.TenantScope ?? "", origin.EventType))) {
          matched.Add(origin);
          continue;
        }
        // #3321: a bucket searched for its excluded events escalates as it would have unsearched.
        mismatch(origin, mine, escalates: excludedUnknown.Contains((origin.TenantScope ?? "", origin.EventType)));
      }
    }
    placements.Record(services, logger, message);
    // #3223: a type lane recorded short over exactly this window, which the window now finds even or over, is decided
    // again, so a deficit repair could never close stops pinning the seal as one repair gave up on.
    if (windowed) {
      await _redecideTypeLanesAsync(services, coordinator, message, mismatchedBuckets, cancellationToken).ConfigureAwait(false);
    }
    await _healProvenTypeLanesAsync(services, coordinator, message, matched, cancellationToken).ConfigureAwait(false);
    if (message.Recheck) {
      // #2723: a re-check of type lanes repair gave up on is a compare over the type's whole history: the heal above is all
      // it does. It never seals, drills down or asks for a repair; the audit and the drain do those.
      return TypeCompared.Compared;
    }
    if (mismatched.Count == 0 && !undecided && completedByHeld.Count > 0) {
      // #3014 (owner's decision 2A): a seal never passes an event nobody positioned, placed or excluded. Held events that
      // complete the window belong in it; the window seals once they are placed there by verification, which a window of
      // one epoch proves. Otherwise the window is undecided and narrows toward the epoch they complete.
      undecided = !await _placeHeldInWindowAsync(services, coordinator, options, message, completedByHeld, settle, cancellationToken)
        .ConfigureAwait(false);
    }
    if (mismatched.Count == 0 && undecided) {
      // #2588: nothing to repair, and nothing proven either: the window is not sealed. #2865: the part of it below the
      // undecided bucket's events may still be proven.
      await _narrowTowardTheFirstUnprovenAsync(services, coordinator, options, message, null, cancellationToken).ConfigureAwait(false);
      return TypeCompared.Compared;
    }
    if (mismatched.Count == 0) {
      // #80-C seal advance — only when the whole window PROVABLY passed: every bucket matched,
      // the answer was one complete chunk, and no resume cursor was pending. #2813: the origin shortens a type-level window
      // until its answer fits one chunk. #3293: a window it cannot narrow enough (one sealed epoch) comes in chunks that
      // name their answer; it is certified from the chunk that completes the answer, every chunk of it having matched, and
      // never from a partial set.
      // #2107: a quiet answer verifies its window only when this service holds nothing there either; and the window must
      // start at or below the seal, or sealing it would certify the history beneath it unverified (a seal reset while a
      // continuation was in flight). #2814: what this service holds there counts only in the types the origin reports.
      // #3293: or the answer came in several chunks, each naming its answer, and this chunk was the last of them to match.
      var assembled = windowed && message.ChunkCount > 1
        && await _completesItsAnswerAsync(services, coordinator, message, cancellationToken).ConfigureAwait(false);
      var outcome = assembled ? TypeCompared.Assembled : TypeCompared.Compared;
      var verifiedWhole = windowed && (message.ChunkCount == 1 || assembled) && message.ResumeAfterStreamId is null
          // #2927: what this service holds there counts without the cut prefix it left out, so a window wholly inside
          // history the origin cut is quiet on both sides.
          && (message.Digests.Count > 0 || !localByBucket.Values.Any(d => originReports(d.EventType)));
      if (verifiedWhole
          && (message.SinceSequence ?? 0) <= await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false)) {
        // A verified whole window is a windowed one, so the origin said where it computed through.
        var through = message.ComputedThrough.GetValueOrDefault();
        await coordinator.AdvanceIntegritySealAsync(message.OriginServiceId, through, cancellationToken)
          .ConfigureAwait(false);
        LogSealAdvanced(logger, message.OriginServiceName, through);
        // #2930: every per-stream row whose window lies below the seal is a gap the advance proved closed, whether the
        // window was narrowed, capped or reached the head. #3051: the seal ends past the window when the advance took the
        // ranges kept above it, and the rows inside those are below the seal too.
        var sealedThrough = Math.Max(through,
          await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false));
        _recordHeals(services, await coordinator.IntegrityHealStreamRowsThroughAsync(message.OriginServiceId, sealedThrough, cancellationToken)
          .ConfigureAwait(false));
        if (message.NarrowingUntil is not null) {
          // #2865: only the first part of a window that did not match is proven. The window above the seal did not match in
          // full, so no match is remembered and no type lane is healed; what is left of the window is narrowed in turn.
          await _narrowTowardTheFirstUnprovenAsync(services, coordinator, options, message, through, cancellationToken)
            .ConfigureAwait(false);
          return outcome;
        }
        // #2349: the window above the seal matched in full; the next audit skips the ask while nothing moves.
        await coordinator.IntegrityRecordCompareOutcomeAsync(message.OriginServiceId, fullMatch: true, cancellationToken)
          .ConfigureAwait(false);
        if (!message.WindowCapped) {
          // #2699: the window reached the settled head, so the whole consumed surface is proven through it.
          await _healTypeLanesThroughAsync(services, coordinator, message.OriginServiceId, through, cancellationToken)
            .ConfigureAwait(false);
        }
        return outcome;
      }
      if (verifiedWhole && message.OriginGeneration is long generation) {
        // #3051: a window above the seal that verified on its own, as a sealing window must: kept beside the seal, against
        // the generation it was verified under, so the seal takes it once it reaches it and no walk asks for it again.
        var keptFrom = message.SinceSequence.GetValueOrDefault();
        var keptUntil = message.ComputedThrough.GetValueOrDefault();
        await coordinator.IntegrityKeepVerifiedRangeAsync(message.OriginServiceId, generation, keptFrom, keptUntil, cancellationToken)
          .ConfigureAwait(false);
        LogVerifiedAboveSealKept(logger, message.OriginServiceName, keptFrom, keptUntil);
        return outcome;
      }
      if (windowed && message.Digests.Count == 0) {
        // #3345: a quiet answer names no bucket to disagree with: what this service holds there, of the types the origin
        // reports, is a surplus over an origin count of zero, and in a sealed epoch it is asked about as any other is.
        await _askAboutSurplusAsync(coordinator, options, message,
          [.. localByBucket.Values.Where(d => originReports(d.EventType)).Select(d => (d with { EventCount = 0 }, (StreamDigest?)d))],
          cancellationToken).ConfigureAwait(false);
      }
      if (windowed) {
        // #2865: a quiet answer over what this service holds there is not proven; the part below what it holds may be. A
        // window that could not seal for another reason (several chunks, a start above the seal) narrows nothing.
        await _narrowTowardTheFirstUnprovenAsync(services, coordinator, options, message, null, cancellationToken).ConfigureAwait(false);
      }
      return TypeCompared.Compared;   // every type roll-up matches: the whole subscribed surface is provably complete.
    }
    if (windowed) {
      // #2349: a window that disagrees is under repair; forgetting the last match makes the next audit ask again.
      await coordinator.IntegrityRecordCompareOutcomeAsync(message.OriginServiceId, fullMatch: false, cancellationToken)
        .ConfigureAwait(false);
      // #2668, #2865: the history below the first unproven position can still be sealed.
      await _narrowTowardTheFirstUnprovenAsync(services, coordinator, options, message, null, cancellationToken, excludedCause)
        .ConfigureAwait(false);
      // #3266: what this service holds more of than the origin folded in a sealed epoch is asked of the origin by id.
      await _askAboutSurplusAsync(coordinator, options, message, mismatchedBuckets, cancellationToken).ConfigureAwait(false);
      if (message.NarrowingUntil is not null) {
        return TypeCompared.Compared;   // #2865: the window this part narrows already drilled down and repaired; the part asks for nothing again.
      }
      // #3052: a type whose difference here is exactly what this service recorded as lost (streams the origin purged before
      // they arrived) is not drilled down again: every stream it would name is recorded already. The window stays unsealed.
      var lossSince = message.SinceSequence.GetValueOrDefault();
      var lossUntil = message.ComputedThrough.GetValueOrDefault();
      var recorded = await _recordedLossesAsync(coordinator, message.OriginServiceId, lossSince, lossUntil, mismatchedBuckets, cancellationToken)
        .ConfigureAwait(false);
      _ = mismatched.RemoveAll(recorded.Contains);
      _ = bulkCandidates.RemoveAll(c => recorded.Contains(c.Origin.EventType));
      if (recorded.Count > 0) {
        LogMismatchIsRecordedLoss(logger, message.OriginServiceName, recorded, lossSince, lossUntil);
      }
      if (mismatched.Count == 0) {
        return TypeCompared.Compared;
      }
    }

    var sender = _resolveSender(services, options);
    if (sender is null) {
      return TypeCompared.Compared;   // no drill-down infrastructure: the mismatch re-audits next cycle.
    }
    var (transport, serializer, _, requester, topic) = sender;

    // Bulk-deficit escalation: a windowed (tenant, type) deficit at or past the threshold skips
    // the stream drill-down entirely — one state-only, range-bounded redelivery of the whole
    // type's window replaces days of 500-stream pages dripping 25 repairs per cycle. The
    // synthetic empty-stream ledger key gives the bulk ask the same attempt backoff every
    // stream-scoped repair gets, so audit cycles never re-ship a window already in flight.
    var bulkEscalated = new HashSet<string>(StringComparer.Ordinal);
    if (bulkCandidates.Count > 0 && options.RepairMode == IntegrityRepairMode.AutoRepairCapped) {
      var ledger = IntegrityRepairSupport.ResolveLedger(services);
      var now = DateTimeOffset.UtcNow;
      var cooldown = TimeSpan.FromMinutes(options.DivergenceReportCooldownMinutes);
      var backoff = TimeSpan.FromSeconds(options.RepairRequestBackoffSeconds);
      var keys = bulkCandidates
        .ConvertAll(c => new IntegrityRepairLedger.DivergenceKey(message.OriginServiceId, c.Origin.TenantScope, c.Origin.EventType, Guid.Empty))
;
      // Report before repair: the durable ledger only grants repairs for KNOWN divergences, and
      // the report row is the operator-facing record of the type-level deficit itself.
      var observations = new IntegrityReportObservation[bulkCandidates.Count];
      for (var i = 0; i < bulkCandidates.Count; i++) {
        var (origin, mine, deficit) = bulkCandidates[i];
        // Every bulk candidate is a deficit by construction (the origin holds more than this store).
        observations[i] = new IntegrityReportObservation(
          keys[i], origin.DigestLo, origin.DigestHi, mine?.DigestLo ?? 0, mine?.DigestHi ?? 0, IsDeficit: true, deficit);
      }
      _ = await ledger.TryBeginReportBatchAsync(observations, now, cooldown, cancellationToken).ConfigureAwait(false);
      // #2723: a type lane holds one window. One repair gave up on for another window is re-armed for this one before the
      // grant below, so the gap here is asked for though it is smaller than the deficit the row recorded. Bulk candidates
      // come only from a windowed comparison, so the window has an end.
      var rearmed = await coordinator.IntegrityRearmTypeLanesForWindowAsync(
        message.OriginServiceId, keys, message.SinceSequence, message.ComputedThrough!.Value, options.MaxRepairAttemptsPerBucket,
        now, cancellationToken).ConfigureAwait(false);
      if (rearmed > 0) {
        LogTypeLanesRearmed(logger, rearmed, message.OriginServiceName, message.ComputedThrough.Value);
      }
      // #2658: granted only once it can leave. A grant whose send was then skipped spent an attempt and recorded neither a
      // wait nor a window, which left the type lane where nothing would ask again. Directed or not at all: without the
      // origin's carried address the ask waits for a checkpoint to teach it.
      var addressable = !string.IsNullOrEmpty(services.GetService<IntegrityGapTracker>()?.GetRequestTopic(message.OriginServiceId));
      if (!addressable) {
        foreach (var (origin, _, _) in bulkCandidates) {
          LogRepairSkippedNoOriginTopic(logger, message.OriginServiceName, origin.EventType, 0);
        }
      }
      IReadOnlyList<bool> grants = !addressable
        ? []
        : await ledger.TryBeginRepairBatchAsync(
            keys, now, backoff, options.MaxRepairAttemptsPerBucket, keys.Count, cancellationToken).ConfigureAwait(false);
      var metrics = services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
      for (var i = 0; i < bulkCandidates.Count; i++) {
        var (origin, _, deficit) = bulkCandidates[i];
        // Only a GRANTED ask excludes the type from the drill-down — that bulk backfill is
        // genuinely in flight and drilling beside it would double-ship the window. A DENIAL must
        // not exclude: the deny may be attempt EXHAUSTION (every ask burned into a broken
        // transport era, and a static origin signature never resets it), and shadow-banning the
        // type from the per-stream path too left the largest deficits permanently unrepairable
        // by every path (observed live). The per-stream keys carry their own backoff/attempts,
        // so a backoff-denied lane drilling down is bounded, not a storm.
        if (i >= grants.Count || !grants[i]) {
          continue;
        }
        bulkEscalated.Add(origin.EventType);
        metrics?.RepairsRequested.Add(1,
          new KeyValuePair<string, object?>("source", "bulk"),
          new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
        // #2034: the bulk request answers the type lane and every per-stream drain row of the type inside its window, so
        // those wait for it instead of re-shipping the same window beside it. #2658: recorded before it is sent, as the
        // drain records (#2223): an answer can outrun the publish, and a send that fails leaves the type lane its window
        // and a wait that lapses, after which the drain asks again over that window.
        _ = await ledger.MarkAnswerPendingAsync(
          [keys[i]], message.SinceSequence ?? 0, message.ComputedThrough,
          now, TimeSpan.FromMinutes(options.RepairAnswerTimeoutMinutes), cancellationToken).ConfigureAwait(false);
        await _sendBulkBackfillRequestAsync(services, options, sender, message, origin.TenantScope, origin.EventType, cancellationToken)
          .ConfigureAwait(false);
        LogBulkBackfillRequested(logger, origin.EventType, origin.TenantScope, deficit, message.OriginServiceName);
      }
    }

    // Least-recently-drilled first: taking the manifest's head every cycle starves every type
    // past the cap forever (deterministic order + deterministic truncation = the same N types
    // consume the budget while the largest deficits never get a single stream-level compare —
    // observed live). Per-process recency is enough: a restart merely resets fairness, and the
    // stable sort keeps manifest order among never-drilled types.
    var drillDown = mismatched
      .Where(t => !bulkEscalated.Contains(t))
      .OrderBy(t => _lastDrilled.TryGetValue((message.OriginServiceId, t), out var at) ? at : DateTimeOffset.MinValue)
      .Take(Math.Max(0, options.MaxDrillDownTypesPerAudit)).ToList();
    if (drillDown.Count == 0) {
      return TypeCompared.Compared;
    }
    var drilledAt = DateTimeOffset.UtcNow;
    foreach (var t in drillDown) {
      _lastDrilled[(message.OriginServiceId, t)] = drilledAt;
    }
    // Directed or not at all: the same rule as the repair request (see
    // _sendRepairRequestAsync): without the origin's carried address the drill-down waits for a
    // checkpoint instead of broadcasting off the requester's own topic.
    var originRequestTopic = services.GetService<IntegrityGapTracker>()?.GetRequestTopic(message.OriginServiceId);
    if (string.IsNullOrEmpty(originRequestTopic)) {
      LogDrillDownSkippedNoOriginTopic(logger, message.OriginServiceName, drillDown.Count);
      return TypeCompared.Compared;
    }
    var since = message.SinceSequence ?? 0;
    Guid? resumeAfter = null;
    if (message.ComputedThrough is long walkUntil) {
      // #2211: a drill-down starts a new walk of its window, with a fresh page budget, from where the last walk the
      // budget stopped left off (the cursor is taken, so it is used once). #2966: the last walk of these types: after the
      // smallest of their cursors, or from the first stream when one of them has none.
      _pagesFollowed.TryRemove((message.OriginServiceId, since, walkUntil), out _);
      resumeAfter = await coordinator.IntegrityTakeDrillCursorAsync(message.OriginServiceId, since, drillDown, cancellationToken)
        .ConfigureAwait(false);
    }
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new RequestIntegrityManifest {
      // #2365: a follow-up ask carries the comparison's trace link, so its answer joins the same trace.
      RequestId = TrackedGuid.New(),
      TraceParent = IntegrityTracing.CurrentTraceParent,
      RequesterService = requester,
      Topic = topic,
      EventTypes = drillDown,
      Level = ManifestLevel.Streams,
      UseRecompute = message.Recomputed,
      // #80-C: the drill-down inherits the window that disagreed; the stream-level exchange
      // (and the repairs it spawns) stay bounded to that range instead of re-shipping history.
      Windowed = windowed,
      SinceSequence = since,
      UntilSequence = message.ComputedThrough,
      MaxDigests = windowed ? options.MaxDigestsPerManifest : null,
      ResumeAfterStreamId = resumeAfter,
      // #3034: count each side's archived history in the window, when this store counts its own the same way.
      CountsArchivedHistory = windowed && coordinator.CountsArchivedHistoryInWindows,
      // #2262: the answer passed the generation guard, so its generation is the one recorded.
      KnownOriginGeneration = message.OriginGeneration,
      RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(message.OriginServiceName, IntegrityPairSide.Consumer, drillDown),
    }, new IntegrityWireAddress(message.OriginServiceName, originRequestTopic, null), cancellationToken).ConfigureAwait(false);
    services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>()?.DrillDownsRequested.Add(1,
      new KeyValuePair<string, object?>(IntegrityManifestTags.ORIGIN, message.OriginServiceName));
    LogDrillDown(logger, drillDown.Count, mismatched.Count, message.OriginServiceName);
    return TypeCompared.Compared;
  }

  /// <summary>
  /// #3054: records, once each, the streams of a stream-level answer the origin named as ones it cannot compare
  /// (<see cref="IntegrityManifest.UncomparableStreamIds"/>, <see cref="IWorkCoordinator.IntegrityRecordUncomparableStreamsAsync"/>),
  /// with one warning per stream recorded, and answers the manifest without them, so neither side compares them. An answer
  /// from an origin that predates the field names none and is returned as it is.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceUncomparableStreamTests.cs:AStreamTheOriginCannotPlaceItsArchivedHistoryOf_IsRecordedOnce_AndNotDrilledIntoEveryCycleAsync</tests>
  private async Task<IntegrityManifest> _recordUncomparableAsync(
      IWorkCoordinator coordinator, IntegrityManifest message,
      Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest> localByBucket, CancellationToken cancellationToken) {
    if (message.UncomparableStreamIds is null) {
      return message;
    }
    var uncomparable = message.UncomparableStreamIds.ToHashSet();
    List<StreamDigest> theirs = [.. message.Digests.Where(d => uncomparable.Contains(d.StreamId))];
    var recorded = await coordinator.IntegrityRecordUncomparableStreamsAsync(message.OriginServiceId, theirs,
      [.. theirs.Select(d => localByBucket.GetValueOrDefault((d.TenantScope, d.EventType, d.StreamId)))],
      message.SinceSequence.GetValueOrDefault(), message.ComputedThrough ?? long.MaxValue, DateTimeOffset.UtcNow,
      cancellationToken).ConfigureAwait(false);
    foreach (var key in recorded) {
      LogStreamCannotBeCompared(logger, key.EventType, key.TenantScope, key.StreamId, message.OriginServiceName);
    }
    return message with { Digests = [.. message.Digests.Where(d => !uncomparable.Contains(d.StreamId))] };
  }

  /// <summary>
  /// #3010: of a windowed stream-level answer's divergent buckets, the equal-count, different-fold ones an earlier audit
  /// already reported with exactly the same digests (<see cref="IWorkCoordinator.IntegrityRecordSettledIdentityDifferencesAsync"/>)
  /// are recorded once as differences no repair changes, with one warning each, and left out of this compare's report: their
  /// window's type-level mismatch is then learned (#3054) and not drilled into every audit, and the seal's narrowing stops
  /// below the unhealable row. A difference seen for the first time, or one whose digests moved (a lane return or a fill
  /// resolving it), is reported as before. A whole-history answer has no window to learn, and is left as it is.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.IdentityDifferences.cs</tests>
  private async Task<List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)>> _recordSettledIdentityDifferencesAsync(
      IWorkCoordinator coordinator, IntegrityManifest message,
      List<(StreamDigest Origin, StreamDigest? Mine, bool IsDeficit, string Reason)> divergent, DateTimeOffset now,
      CancellationToken cancellationToken) {
    var identities = divergent.FindAll(d => d.Reason == IDENTITY_MISMATCH);
    if (message.ComputedThrough is not long until || identities.Count == 0) {
      return divergent;
    }
    var recorded = await coordinator.IntegrityRecordSettledIdentityDifferencesAsync(message.OriginServiceId,
      identities.ConvertAll(d => d.Origin), identities.ConvertAll(d => d.Mine), message.SinceSequence.GetValueOrDefault(), until,
      now, cancellationToken).ConfigureAwait(false);
    if (recorded.Count == 0) {
      return divergent;
    }
    foreach (var settled in recorded) {
      // Warned about once, when recorded; left out of every report after.
      if (settled.RecordedNow) {
        LogIdentityDifferenceRecorded(logger, settled.Key.EventType, settled.Key.TenantScope, settled.Key.StreamId, message.OriginServiceName);
      }
    }
    var keys = recorded.Select(k => (k.Key.TenantScope ?? "", k.Key.EventType, k.Key.StreamId)).ToHashSet();
    return divergent.FindAll(d => !keys.Contains((d.Origin.TenantScope ?? "", d.Origin.EventType, d.Origin.StreamId)));
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Integrity audit: {EventType} (tenant {TenantScope}) on stream {StreamId} holds as many events as origin "
            + "'{OriginServiceName}' under other identities, the same way two audits running, which no redelivery changes. "
            + "Recorded once as a difference no repair changes; the window it sits in is not drilled into again and is never "
            + "sealed over (#3010)")]
  private static partial void LogIdentityDifferenceRecorded(ILogger logger, string eventType, string? tenantScope, Guid streamId, string originServiceName);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Integrity audit cannot compare {EventType} (tenant {TenantScope}) on stream {StreamId} with origin '{OriginServiceName}': "
            + "the origin cannot place its archived history of the stream in a window (archived before it kept each event's place). "
            + "Recorded once as a difference no repair changes; the stream is not compared or drilled into again, and the "
            + "window it sits in is never sealed over (#3054)")]
  private static partial void LogStreamCannotBeCompared(ILogger logger, string eventType, string? tenantScope, Guid streamId, string originServiceName);

  /// <summary>
  /// #3052: the mismatched types of a windowed comparison whose difference, in every (tenant) bucket of the type, is
  /// exactly what this service recorded as lost in the window <c>[since, until)</c>
  /// (<see cref="IWorkCoordinator.IntegrityWindowMismatchIsRecordedLossAsync"/>). #3054: or, failing that, the difference
  /// the streams the origin cannot compare were learned to explain there
  /// (<see cref="IWorkCoordinator.IntegrityWindowMismatchIsUncomparableAsync"/>).
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedBeforeReceiptTests.cs:AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceUncomparableStreamTests.cs:AStreamTheOriginCannotPlaceItsArchivedHistoryOf_IsRecordedOnce_AndNotDrilledIntoEveryCycleAsync</tests>
  private static async Task<HashSet<string>> _recordedLossesAsync(
      IWorkCoordinator coordinator, Guid originServiceId, long since, long until,
      List<(StreamDigest Origin, StreamDigest? Mine)> buckets, CancellationToken cancellationToken) {
    var recorded = new HashSet<string>(StringComparer.Ordinal);
    foreach (var type in buckets.GroupBy(b => b.Origin.EventType, StringComparer.Ordinal)) {
      var all = true;
      foreach (var (origin, mine) in type) {
        var (lo, hi, count) = IntegrityDigestMath.Difference(origin, mine);
        all &= await coordinator.IntegrityWindowMismatchIsRecordedLossAsync(
                 originServiceId, origin.TenantScope, origin.EventType, since, until, lo, hi, count, cancellationToken).ConfigureAwait(false)
               || await coordinator.IntegrityWindowMismatchIsUncomparableAsync(
                 originServiceId, origin.TenantScope, origin.EventType, since, until, lo, hi, count, cancellationToken).ConfigureAwait(false);
      }
      if (all) {
        recorded.Add(type.Key);
      }
    }
    return recorded;
  }

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Integrity audit vs origin '{OriginServiceName}': the mismatch of {EventTypes} in [{Since}, {Until}) is what this service recorded as lost (streams the origin purged before they arrived, #3052) or what the streams the origin cannot compare explain (#3054); not drilled down again, and the window stays unsealed")]
  private static partial void LogMismatchIsRecordedLoss(ILogger logger, string originServiceName, IEnumerable<string> eventTypes, long since, long until);

  /// <summary>
  /// #2702: forgets the per-stream rows a complete re-check answer shows absent on both sides: of the types the re-check
  /// asked for that this service compares, the rows the answer's window covered whose stream the answer did not name and
  /// of which this service holds no digest (<see cref="IWorkCoordinator.IntegrityHealBucketsAbsentOnBothSidesAsync"/>).
  /// A stream holding only ephemeral events on both sides is such a bucket: no digest counts them, so no comparison could
  /// ever read it as matched. Each heal is recorded on the heal histogram.
  /// </summary>
  /// <returns>The rows forgotten.</returns>
  /// <docs>resilience/stream-integrity#a-bucket-absent-on-both-sides-is-healed</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.HealPaths.cs</tests>
  private static async Task<int> _healAbsentOnBothSidesAsync(
      IServiceProvider services, IWorkCoordinator coordinator, IntegrityManifest answered, Predicate<string> compares,
      CancellationToken cancellationToken) {
    var types = answered.RequestedEventTypes!.Where(t => compares(t)).ToList();
    if (types.Count == 0) {
      return 0;
    }
    var ages = await coordinator.IntegrityHealBucketsAbsentOnBothSidesAsync(
      answered.OriginServiceId, types, answered.SinceSequence, answered.ComputedThrough,
      [.. answered.Digests.Select(d => d.StreamId).Distinct()], cancellationToken).ConfigureAwait(false);
    _recordHeals(services, ages);
    return ages?.Count ?? 0;
  }

  /// <summary>
  /// #2815: asks the store what a windowed re-check answer proves of the origin's rows
  /// (<see cref="IWorkCoordinator.IntegrityProveRecheckWindowAsync"/>): the <paramref name="matched"/> buckets, and, on a
  /// page that states its stream bounds, the rows of the asked types this service compares whose stream the page did not
  /// name. Each heal is recorded on the heal histogram. A store that cannot prove a slice leaves the matched buckets to
  /// the caller's heal, and, for a complete answer, heals by absence as #2702 does.
  /// </summary>
  /// <returns>The rows removed, and whether the store decided the matched buckets.</returns>
  /// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.RecheckWalk.cs</tests>
  private async Task<(int Cleared, bool ByStore)> _proveRecheckWindowAsync(
      IServiceProvider services, IWorkCoordinator coordinator, IntegrityManifest answered,
      List<IntegrityRepairLedger.DivergenceKey> matched, Predicate<string> compares, CancellationToken cancellationToken) {
    var judgesUnnamed = _judgesUnnamed(answered);
    List<string> unnamed = judgesUnnamed ? [.. answered.RequestedEventTypes!.Where(t => compares(t))] : [];
    if (matched.Count == 0 && unnamed.Count == 0) {
      return (0, true);   // nothing to prove, and nothing for any other heal either.
    }
    var outcome = await coordinator.IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = answered.OriginServiceId,
      Since = answered.SinceSequence ?? 0,
      Through = answered.ComputedThrough!.Value,
      Matched = [.. matched],
      UnnamedTypes = unnamed,
      PageAfterStreamId = judgesUnnamed ? answered.PageAfterStreamId : null,
      PageThroughStreamId = answered.ResumeAfterStreamId,
      PresentStreams = [.. answered.Digests.Select(d => d.StreamId).Distinct()],
      OnlyStreams = answered.RequestedStreamIds,
    }, cancellationToken).ConfigureAwait(false);
    if (outcome is null) {
      var absent = judgesUnnamed && _isCompleteRecheck(answered)
        ? await _healAbsentOnBothSidesAsync(services, coordinator, answered, compares, cancellationToken).ConfigureAwait(false)
        : 0;
      return (absent, false);
    }
    _recordHeals(services, outcome.HealAges);
    LogRecheckWindowProven(logger, answered.OriginServiceName, answered.SinceSequence ?? 0, answered.ComputedThrough.Value,
      outcome.HealAges.Count, outcome.Advanced);
    return (outcome.HealAges.Count, true);
  }

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Windowed comparison of '{OriginServiceName}' proved [{Since}, {Through}): {Healed} row(s) healed, {Advanced} row(s) moved on to the rest of their window (#2815, #2861)")]
  private static partial void LogRecheckWindowProven(ILogger logger, string originServiceName, long since, long through, int healed, int advanced);

  /// <summary>
  /// #2699: the comparison proved the whole consumed surface through <paramref name="through"/>, so every type-lane row
  /// of the origin recorded through it is a gap already closed, including the row of a type whose whole history sits
  /// below the seal (it is in no window's answer, so <see cref="_healProvenTypeLanesAsync"/> never reaches it). Each heal
  /// is recorded on the heal histogram.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-proven-surface-heals-every-type-lane</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.HealPaths.cs</tests>
  private static async Task _healTypeLanesThroughAsync(
      IServiceProvider services, IWorkCoordinator coordinator, Guid originServiceId, long through,
      CancellationToken cancellationToken) =>
    _recordHeals(services,
      await coordinator.IntegrityHealTypeLanesThroughAsync(originServiceId, through, cancellationToken).ConfigureAwait(false));

  private static void _recordHeals(IServiceProvider services, IReadOnlyList<double>? ages) {
    var metrics = services.GetService<StreamIntegrityMetrics>();
    foreach (var age in ages ?? []) {
      metrics?.BucketHealSeconds.Record(age);
    }
  }

  /// <summary>
  /// #3223: the type lanes of a windowed comparison that are not short (this service holds as many events of the type in
  /// the window as the origin, or more), recorded as such on a row the ledger holds as a deficit over exactly this window.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-type-lane-is-asked-for-the-window-it-is-short-in</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceTypeRowDecidedAgainTests.cs:ATypeRowRepairGaveUpOn_ItsWindowNowHoldingMoreHere_IsNoLongerADeficit_AndItsLadderIsClearedAsync</tests>
  private async Task _redecideTypeLanesAsync(
      IServiceProvider services, IWorkCoordinator coordinator, IntegrityManifest message,
      List<(StreamDigest Origin, StreamDigest? Mine)> mismatched, CancellationToken cancellationToken) {
    var notShort = new List<IntegrityReportObservation>();
    foreach (var (origin, mine) in mismatched) {
      if (mine is not null && mine.EventCount >= origin.EventCount) {
        notShort.Add(new IntegrityReportObservation(
          new IntegrityRepairLedger.DivergenceKey(message.OriginServiceId, origin.TenantScope, origin.EventType, Guid.Empty),
          origin.DigestLo, origin.DigestHi, mine.DigestLo, mine.DigestHi, IsDeficit: false, origin.EventCount - mine.EventCount));
      }
    }
    if (notShort.Count == 0) {
      return;
    }
    var through = message.ComputedThrough.GetValueOrDefault();
    var decided = await coordinator.IntegrityRedecideTypeLanesAsync(message.OriginServiceId, notShort, message.SinceSequence,
      through, _clock(services).GetUtcNow(), cancellationToken).ConfigureAwait(false);
    if (decided > 0) {
      LogTypeLanesDecidedAgain(logger, decided, message.OriginServiceName, message.SinceSequence ?? 0, through);
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': {Count} type lane(s) recorded short over window [{WindowFrom}, {WindowUntil}) are no longer short there and were decided again: each records the window's difference, and its spent repair ladder no longer pins the seal (#3223)")]
  private static partial void LogTypeLanesDecidedAgain(ILogger logger, int count, string originServiceName, long windowFrom, long windowUntil);

  /// <summary>
  /// #2207: heals the type-lane ledger row (the empty stream) of every (tenant, type) this answer proves complete, so a
  /// deficit recorded on the type lane, by a bulk backfill or a checkpoint gap, clears once the type compares equal
  /// instead of waiting for a checkpoint window heal that a type with no new traffic never gets. The same proof covers
  /// every stream of the type, so every per-stream row of that (origin, tenant, type) is a phantom and is forgotten in
  /// the same step (phantom heal); a type with a stream genuinely missing has a roll-up that disagrees and never reaches
  /// here.
  /// </summary>
  /// <remarks>
  /// A match is proof only when both sides were counted over the whole history of the type: a full-history answer
  /// (no window), or a window that starts at or below the seal (everything beneath it was verified) and reached the
  /// origin's settled head (the origin did not cap it). A window above the seal or a capped one proves only itself, and
  /// the recorded deficit may lie outside it, so its matches heal nothing. Only a <see cref="HeldWindowVerdict.Matches"/>
  /// verdict reaches here: an undecided type (events held without the origin's sequence that fill the count but not the
  /// fold) is not proven. Each heal records its age on the heal histogram, as every other heal does.
  /// </remarks>
  /// <docs>resilience/stream-integrity#a-matching-type-heals-its-type-lane</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.TypeLaneHeal.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.PhantomHeal.cs</tests>
  private static async Task _healProvenTypeLanesAsync(
      IServiceProvider services, IWorkCoordinator coordinator, IntegrityManifest message, List<StreamDigest> matched,
      CancellationToken cancellationToken) {
    // #2865: a narrowed answer proves only the first part of its window; a type's recorded gap may lie above it.
    if (matched.Count == 0 || message.NarrowingUntil is not null) {
      return;
    }
    if (message.ComputedThrough is not null
        && (message.WindowCapped
            || (message.SinceSequence ?? 0) > await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false))) {
      return;
    }
    var ledger = IntegrityRepairSupport.ResolveLedger(services);
    // The same proof covers every stream of the type, so its per-stream rows are phantoms and go with the type lane.
    var ages = await ledger.MarkTypesHealedWithAgesAsync(
      matched.ConvertAll(d => new IntegrityRepairLedger.DivergenceKey(message.OriginServiceId, d.TenantScope, d.EventType, Guid.Empty)),
      cancellationToken).ConfigureAwait(false);
    var metrics = services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    foreach (var age in ages) {
      metrics?.BucketHealSeconds.Record(age);
    }
  }

  /// <summary>
  /// #2107: asks the origin for the next window of this audit (<paramref name="next"/>), from where the capped one
  /// stopped, so the rest of the settled history is compared in bounded slices now rather than one slice per audit
  /// interval. Directed or not at all, as every integrity request: without the origin's address the next scheduled audit
  /// continues from the seal.
  /// </summary>
  private async Task _continueAfterCappedWindowAsync(
      IServiceProvider services, StreamIntegrityOptions options, IntegrityManifest message, TypeWindowAsk next,
      CancellationToken cancellationToken) {
    if (!await _askTypeWindowAsync(services, options, message, next, cancellationToken).ConfigureAwait(false)) {
      LogCappedWindowNotContinued(logger, message.OriginServiceName, next.Since);
      return;
    }
    LogCappedWindowContinued(logger, message.OriginServiceName, next.Since, next.Window);
  }

  /// <summary>
  /// #3014: places the events held without the origin's sequence that completed <paramref name="buckets"/> of a windowed
  /// type-level answer in the window's epoch, by verification (<see cref="IWorkCoordinator.IntegrityPlaceHeldInWindowAsync"/>).
  /// True when they were placed, so the window is proven; false leaves it undecided.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:WindowedType_HeldEventsCompletingTheWindow_ArePlacedInIt_AndTheSealAdvancesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:WindowedType_HeldEventsCompletingTheWindow_ThatNothingPlaces_LeaveTheWindowUnsealedAsync</tests>
  private async Task<bool> _placeHeldInWindowAsync(
      IServiceProvider services, IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      List<StreamDigest> buckets, TimeSpan settle, CancellationToken cancellationToken) {
    // Only a windowed answer folds held events in, so the window is always bounded here.
    var through = message.ComputedThrough.GetValueOrDefault();
    var since = message.SinceSequence.GetValueOrDefault();
    var placed = await coordinator.IntegrityPlaceHeldInWindowAsync(message.OriginServiceId, since, through, buckets,
      options.OriginPositionFill.UnknownAnswersBeforeResolution, settle, cancellationToken).ConfigureAwait(false);
    if (placed > 0) {
      LogHeldPlacedInWindow(logger, message.OriginServiceName, placed, since, through);
      return true;
    }
    LogHeldWindowUndecided(logger, message.OriginServiceName, since, through);
    // #3164, #3201: recorded where it is logged, with stop_from >= the consumer's seal when an aligned epoch starts below it.
    var seal = await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false);
    await coordinator.IntegrityRecordSealStopAsync(message.OriginServiceId, IntegritySealStops.HELD_EVENTS, Math.Max(since, seal), through,
      _clock(services).GetUtcNow(), cancellationToken).ConfigureAwait(false);
    return false;
  }

  /// <summary>
  /// #3266: the buckets of a mismatched window this service holds more of than the origin folded. In a window that is one
  /// sealed epoch, their positioned events are events the origin may have lost after delivering them, with no purge or
  /// position record: no deficit search, position fill or duplicate rule ever asks about them, and the seal stays at the
  /// epoch. Each is recorded for the position fill to ask the origin about by id
  /// (<see cref="IWorkCoordinator.IntegrityRecordSurplusAsync"/>, which decides whether the window is one sealed epoch); an
  /// event the origin answers it does not hold becomes the <c>origin_lost_positioned_events</c> health fact. Nothing is
  /// excluded here.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:WindowedType_ASurplusInASealedEpoch_IsRecordedToAskTheOriginAbout_AndEachOutcomeIsLoggedAsync</tests>
  private async Task _askAboutSurplusAsync(IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      List<(StreamDigest Origin, StreamDigest? Mine)> buckets, CancellationToken cancellationToken) {
    List<SurplusBucket> surplus = [.. buckets
      .Where(b => (b.Mine?.EventCount ?? 0) > b.Origin.EventCount)
      .Select(b => new SurplusBucket(b.Origin.TenantScope, b.Origin.EventType, b.Origin.EventCount, b.Mine!.EventCount))];
    if (surplus.Count == 0) {
      return;
    }
    var since = message.SinceSequence.GetValueOrDefault();
    var through = message.ComputedThrough.GetValueOrDefault();
    var bound = options.OriginPositionFill.SurplusAskMaxEventsPerBucket;
    var outcomes = await coordinator.IntegrityRecordSurplusAsync(message.OriginServiceId, since, through, surplus, bound, cancellationToken)
      .ConfigureAwait(false);
    foreach (var outcome in outcomes) {
      if (outcome.Outcome == SurplusAskOutcome.OVER_BOUND) {
        LogSurplusOverBound(logger, message.OriginServiceName, outcome.EventType, outcome.TenantScope, since, through, bound);
      } else if (outcome.Recorded > 0) {
        LogSurplusAsked(logger, message.OriginServiceName, outcome.Recorded, outcome.EventType, outcome.TenantScope, since, through);
      }
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': this service holds more {EventType} (tenant '{TenantScope}') in the " +
              "sealed epoch [{Since}, {Through}) than the origin folded; {Recorded} of its positioned events there are asked of " +
              "the origin by id, and any it answers it no longer holds is reported as origin_lost_positioned_events (#3266)")]
  private static partial void LogSurplusAsked(ILogger logger, string originServiceName, int recorded, string eventType, string tenantScope,
    long since, long through);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A source-generated log message: each parameter is a structured field an operator filters on (origin, bucket, epoch, bound).")]
  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Integrity vs origin '{OriginServiceName}': this service holds more {EventType} (tenant '{TenantScope}') in the " +
              "sealed epoch [{Since}, {Through}) than the origin folded, but more of them than " +
              "Whizbang:StreamIntegrity:OriginPositionFill:SurplusAskMaxEventsPerBucket ({MaxEvents}) allows to ask about; none is " +
              "asked, and the seal stays at the epoch until a wider bound, the origin or an operator settles it (#3266)")]
  private static partial void LogSurplusOverBound(ILogger logger, string originServiceName, string eventType, string tenantScope,
    long since, long through, int maxEvents);

  /// <summary>
  /// #3071, #3075: searches each bucket whose held events cover the window's deficit without all of them belonging there for
  /// the one subset the digest difference names, and places it by verification
  /// (<see cref="IWorkCoordinator.IntegrityPlaceHeldSubsetsInWindowAsync"/>). Returns the (tenant, type) buckets placed:
  /// each is proven, the window's fold here with the subset equalling the origin's. Every outcome is counted and logged.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:WindowedType_AHeldSubsetTheDifferenceNames_IsPlacedInTheEpoch_AndTheSealAdvancesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:WindowedType_AHeldSubsetNothingPlaces_IsAMismatch_AndItsOutcomeIsCountedAsync</tests>
  private async Task<(HashSet<(string Tenant, string Type)> Placed, ExcludedCause Excluded)> _placeHeldSubsetsAsync(
      IServiceProvider services, IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      HeldSubsetSearch search, CancellationToken cancellationToken) {
    var since = message.SinceSequence.GetValueOrDefault();
    var through = message.ComputedThrough.GetValueOrDefault();
    var fill = options.OriginPositionFill;
    var outcomes = await coordinator.IntegrityPlaceHeldSubsetsInWindowAsync(message.OriginServiceId, since, through,
      [.. search.Buckets.Select(b => b.Origin)], fill.UnknownAnswersBeforeResolution, search.Settle, fill.HeldSubsetMaxCandidates,
      fill.HeldSubsetMaxCombinations, fill.HeldSubsetMaxPairs, cancellationToken).ConfigureAwait(false);
    var metrics = services.GetService<StreamIntegrityMetrics>();
    var placed = new HashSet<(string Tenant, string Type)>();
    var excluded = default(ExcludedCause);
    foreach (var outcome in outcomes) {
      metrics?.HeldSubsetSearches.Add(1, new KeyValuePair<string, object?>("outcome", outcome.Outcome));
      if (outcome.Placed > 0) {
        placed.Add((outcome.TenantScope, outcome.EventType));
      }
      LogHeldSubset(logger, message.OriginServiceName, outcome.EventType, since, through, outcome.Outcome, outcome.Placed);
      if (outcome.Excluded > 0) {
        excluded = excluded with { Counted = excluded.Counted + outcome.Excluded };
        LogExcludedStillCounted(logger, message.OriginServiceName, outcome.Excluded, outcome.EventType, outcome.TenantScope, since, through);
      }
      if (outcome.Outcome == HeldSubsetOutcome.SEARCH_OVER_BOUND) {
        if (search.WithUnknownExclusions.Contains((outcome.TenantScope, outcome.EventType))) {
          excluded = excluded with { OverBound = excluded.OverBound + 1 };
        }
        LogHeldSubsetSearchOverBound(logger, message.OriginServiceName, outcome.EventType, outcome.TenantScope, since, through,
          outcome.Deficit, outcome.Candidates, fill.HeldSubsetMaxPairs);
      }
    }
    return (placed, excluded);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A source-generated log message: each parameter is a structured field an operator filters on (origin, bucket, epoch, deficit, candidates, bound).")]
  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Integrity vs origin '{OriginServiceName}': the held-subset search of {EventType} (tenant '{TenantScope}') in the " +
              "epoch [{Since}, {Through}) stopped at its work bound: {Candidates} held events (any an operator excluded as unknown " +
              "to the origin included, #3321) could hold the {Deficit} the epoch " +
              "lacks, which reads more pairs than Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxPairs ({MaxPairs}) " +
              "allows. Nothing is placed and the seal stays at the epoch until a wider bound, a position or an exclusion settles " +
              "it (#3243)")]
  private static partial void LogHeldSubsetSearchOverBound(ILogger logger, string originServiceName, string eventType, string tenantScope,
    long since, long through, int? deficit, int candidates, int maxPairs);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': {Count} excluded event(s) of {EventType} (tenant '{TenantScope}') the origin " +
              "answered unknown are what the sealed epoch [{Since}, {Through}) lacks, by digest: the origin purged them before it " +
              "kept their positions and still counts them. Their marks record the epoch, and the answer is compared without " +
              "them (#3321)")]
  private static partial void LogExcludedStillCounted(ILogger logger, string originServiceName, int count, string eventType, string tenantScope,
    long since, long through);

  /// <summary>
  /// What one compare sends to the held-subset search: the short buckets, those of them that hold an excluded event the origin
  /// answered unknown (#3321), and the settle horizon.
  /// </summary>
  private sealed record HeldSubsetSearch(
    List<(StreamDigest Origin, StreamDigest? Mine)> Buckets, HashSet<(string Tenant, string Type)> WithUnknownExclusions, TimeSpan Settle);

  /// <summary>
  /// #3321: what the held-subset search found of the events an operator excluded as unknown to the origin, in one compare:
  /// <paramref name="Counted"/> the origin was proven to count, and <paramref name="OverBound"/> buckets whose search stopped
  /// at its bound.
  /// </summary>
  private readonly record struct ExcludedCause(int Counted, int OverBound) {
    /// <summary>Whether excluded events are among what the window lacks.</summary>
    public bool Any => Counted + OverBound > 0;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': the held-subset search of {EventType} in the window [{Since}, {Through}) " +
              "ended {Outcome}, {Placed} event(s) placed by verification; anything but placed leaves the bucket a mismatch (#3071, #3075)")]
  private static partial void LogHeldSubset(ILogger logger, string originServiceName, string eventType, long since, long through,
    string outcome, int placed);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': {Placed} event(s) held without the origin's position completed the " +
              "window [{Since}, {Through}), one epoch, and are placed in it by verification (#3014)")]
  private static partial void LogHeldPlacedInWindow(ILogger logger, string originServiceName, int placed, long since, long through);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': the window [{Since}, {Through}) matches only with events held " +
              "without the origin's position, which could not be placed in it (a window wider than one epoch, or an event " +
              "the origin may still position); the seal stops before it until they are positioned, placed or excluded (#3014)")]
  private static partial void LogHeldWindowUndecided(ILogger logger, string originServiceName, long since, long through);

  /// <summary>
  /// #3024: the audit's walk goes on from the seal the generation guard just lowered, instead of leaving re-verification to
  /// the next audit (owner's decision, 2026-12-10: no audit only learns of a rewrite). Only the walk's own answer goes on,
  /// a type-level window that is neither a narrowing nor a re-check: a drill-down, a narrowing or a re-check belongs to a
  /// window the walk asks again. The skipped window is charged to the walk's budget like any other, since the origin folded
  /// it, so the re-ask is bounded by the budget that bounds every walk. A service that consumes and absorbs nothing asks
  /// nothing, as its audit asks nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-audit-that-learns-of-a-rewrite-re-verifies-at-once</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.RewriteReverify.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceRewriteTests.cs:OnceTheOriginStopsRewriting_TheSealReturnsToTheHead_InTheAuditsItsHistoryNeedsAsync</tests>
  private async Task _reverifyFromTheLoweredSealAsync(
      IServiceProvider services, StreamIntegrityOptions options, IWorkCoordinator coordinator, IntegrityManifest message,
      CancellationToken cancellationToken) {
    if (message.Level != ManifestLevel.Types || message.ComputedThrough is not long through || message.NarrowingUntil is not null
        || message.Recheck) {
      return;
    }
    // The audit asks nothing of a service that consumes and absorbs nothing; an ask for no type would be answered quiet and
    // seal what it never compared.
    if (ConsumedMessageTypes.EventTypeNames(services).Count == 0 && ConsumedMessageTypes.AbsorbedNamespaces(services).Count == 0) {
      return;
    }
    var window = Math.Max(1, message.WindowNumber);
    var width = Math.Max(0, through - (message.SinceSequence ?? through));
    long? walked = message.AuditPositionsWalked is long before ? before + width : null;
    var spent = walked is long positions
      ? positions >= (long)options.MaxAuditWindowsPerAudit * options.MaxAuditWindowSequences
      : window >= options.MaxAuditWindowsPerAudit;
    if (spent) {
      LogAuditWindowBudgetSpent(logger, message.OriginServiceName, window, through);
      return;
    }
    var seal = await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false);
    await _continueAfterCappedWindowAsync(services, options, message, new TypeWindowAsk(seal, null, window + 1, null, walked),
      cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// One type-level window a walk asks for: from <paramref name="Since"/> (to <paramref name="Until"/> when bounded),
  /// numbered <paramref name="Window"/>, with (#2813) the width hint after a shortened window and the positions the walk
  /// covered so far (null when unknown).
  /// </summary>
  private sealed record TypeWindowAsk(long Since, long? Until, int Window, long? WidthHint, long? PositionsWalked, long? NarrowingUntil = null);

  /// <summary>What a type-level compare did, for the walk that follows it.</summary>
  private enum TypeCompared {
    /// <summary>Nothing was compared (the engine cannot fold the window).</summary>
    NotCompared,
    /// <summary>The answer was compared.</summary>
    Compared,
    /// <summary>#3293: the answer came in several chunks and this one completed it: every chunk matched.</summary>
    Assembled,
  }

  /// <summary>
  /// #3293: records that this matched chunk of a windowed type-level answer in several chunks matched, and says whether it
  /// was the last of its answer's chunks to match (<see cref="IWorkCoordinator.IntegrityRecordAnswerChunkAsync"/>), so the
  /// window is certified once, from it. A chunk that names no answer (an origin that predates it, or a part the transport
  /// limit split further) or a place outside its count cannot complete one; it, and a chunk that finds an earlier answer for
  /// the same window never completed, records the seal stop <see cref="IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK"/> at
  /// the seal when the window holds it, so the health report names the real cause.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.ChunkAssembly.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceChunkedEpochTests.cs</tests>
  private async Task<bool> _completesItsAnswerAsync(
      IServiceProvider services, IWorkCoordinator coordinator, IntegrityManifest message, CancellationToken cancellationToken) {
    var since = message.SinceSequence.GetValueOrDefault();
    var through = message.ComputedThrough.GetValueOrDefault();
    var now = _clock(services).GetUtcNow();
    if (message.AnswerId is Guid answer && message.ChunkIndex is int index && index >= 0 && index < message.ChunkCount) {
      var recorded = await coordinator.IntegrityRecordAnswerChunkAsync(
        message.OriginServiceId, answer, index, message.ChunkCount, since, through, now, cancellationToken).ConfigureAwait(false);
      if (recorded.Completed) {
        LogAnswerAssembled(logger, message.OriginServiceName, message.ChunkCount, since, through);
        return true;
      }
      if (!recorded.EarlierIncomplete) {
        return false;   // the rest of the answer is still coming in
      }
    }
    var seal = await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false);
    if (since <= seal && seal < through) {
      LogAnswerOverOneChunk(logger, message.OriginServiceName, seal, through, message.ChunkCount, message.AnswerDigestCount);
      await coordinator.IntegrityRecordSealStopAsync(message.OriginServiceId, IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK, seal,
        through, now, cancellationToken).ConfigureAwait(false);
    }
    return false;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': every one of the {ChunkCount} chunks of the answer for the window " +
              "[{Since}, {Through}) matched, so the window is certified from them (#3293)")]
  private static partial void LogAnswerAssembled(ILogger logger, string originServiceName, int chunkCount, long since, long through);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': the window [{Since}, {Through}) matched, but its answer came in " +
              "{ChunkCount} manifest chunks holding {AnswerDigests} digests (blank: the origin does not say) and cannot be " +
              "certified from them: the origin predates answers assembled across chunks, a chunk was split further to fit the " +
              "transport, or an earlier answer for the window never had every chunk compared. The seal stops there " +
              "(epoch_answer_over_one_chunk); upgrade the origin, or raise Whizbang:StreamIntegrity:MaxDigestsPerManifest on " +
              "it above the digest count while one answer still fits a transport message (#3293)")]
  private static partial void LogAnswerOverOneChunk(
    ILogger logger, string originServiceName, long since, long through, int chunkCount, int? answerDigests);

  /// <summary>
  /// #2865: narrows a window toward its first unproven position, so the seal advances through the longest fully proven
  /// prefix of the window instead of only through a window that matched whole. A position is proven when a compare of a
  /// window holding it, starting at or below the seal and answered in one chunk, found every roll-up equal on both sides.
  /// The first unproven position of a window lies in a range from the seal: the whole window when it did not match
  /// (<paramref name="provenThrough"/> null), or, after a narrowed part matched and sealed through
  /// <paramref name="provenThrough"/>, the rest of the range the narrowed ask carried. This asks the origin for the first
  /// part of that range from the seal; its answer is compared like any other window, a match sealing that part and a
  /// mismatch narrowing it in turn, so the seal ends exactly at the first unproven position after at most the binary
  /// logarithm of the window's width in asks.
  /// </summary>
  /// <remarks>
  /// #2668: the seal advances up to, never past, the lowest discrepancy repair gave up on. When that gap's floor lies
  /// inside the range, the first part asked for ends at the floor, the history most likely to match; a floor at or below
  /// the seal is the first unproven position already, and nothing is asked: the operator repairs or excludes it. Only a
  /// single-chunk answer narrows, so a window is not narrowed once per chunk; a window starting above the seal (the history
  /// between them has not matched in this compare) and a range of one position ask nothing, and the ledger is read only
  /// when there is something to narrow. Each ask carries the seal (#2816), so the origin records the proven prefix.
  /// </remarks>
  /// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
  /// <docs>resilience/stream-integrity#a-seal-advances-below-a-gap</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.ProvenPrefix.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.SealBelowGap.cs</tests>
  private async Task _narrowTowardTheFirstUnprovenAsync(
      IServiceProvider services, IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      long? provenThrough, CancellationToken cancellationToken, ExcludedCause excluded = default) {
    if (await _rangeToNarrowAsync(coordinator, message, provenThrough, cancellationToken).ConfigureAwait(false)
        is not (long from, long until)) {
      return;
    }
    if (message.EpochWidth is long width && message.EpochSealedEnd is long sealedEnd
        && new IntegrityEpochGrid(width, sealedEnd).IsWithinOneEpoch(from, until)) {
      // #2927: the origin answers no window narrower than one of its sealed epochs, so this one cannot be narrowed: the seal
      // stays at the epoch, and the next audit asks again.
      var reason = _logStoppedAtEpoch(message.OriginServiceName, from, until, width, excluded);
      // #3164: recorded where it is logged, so the health report says why the seal stops while it does.
      await coordinator.IntegrityRecordSealStopAsync(message.OriginServiceId, reason, from, until,
        _clock(services).GetUtcNow(), cancellationToken).ConfigureAwait(false);
      return;
    }
    if (until - from <= 1) {
      // One position left: it is the first unproven one. None: a window that ends at or below the seal re-checked sealed
      // history, and there is nothing in it to narrow.
      if (until - from == 1) {
        await _pinAsync(services, coordinator, options, message, from, cancellationToken).ConfigureAwait(false);
      }
      return;
    }
    var floor = await coordinator.IntegrityLowestUnresolvedDiscrepancyAsync(
      message.OriginServiceId, options.MaxRepairAttemptsPerBucket, cancellationToken).ConfigureAwait(false);
    if (floor is long atOrBelow && atOrBelow <= from) {
      return;
    }
    var pinned = provenThrough is null
      ? await _pinAtAsync(services, coordinator, options, message, from, cancellationToken).ConfigureAwait(false)
      : PinState.None;
    if (pinned == PinState.Holds) {
      LogPinHolds(logger, message.OriginServiceName, from);
      return;
    }
    // A pin whose position moved is asked alone first: a match seals it, and the rest of the window narrows from there.
    var end = floor is long gap && gap < until ? gap : from + ((until - from) / 2);
    if (pinned == PinState.Moved) {
      end = from + 1;
    }
    // The answer must not walk on: the window that did not match already continues the walk from where it stopped, and an
    // origin that predates the echo answers the last window of the walk.
    if (await _askTypeWindowAsync(services, options, message,
          new TypeWindowAsk(from, end, options.MaxAuditWindowsPerAudit, null, null, until), cancellationToken).ConfigureAwait(false)) {
      LogNarrowedTowardFirstUnproven(logger, message.OriginServiceName, from, end, until);
    }
  }

  /// <summary>
  /// #2865: the range the first unproven position lies in, from the seal: after a narrowed part matched and sealed through
  /// <paramref name="provenThrough"/>, the rest of the range the part carried; otherwise the window that did not match, when
  /// it came in one chunk and starts at or below the seal. Null when there is nothing to narrow.
  /// </summary>
  private static async Task<(long From, long Until)?> _rangeToNarrowAsync(
      IWorkCoordinator coordinator, IntegrityManifest message, long? provenThrough, CancellationToken cancellationToken) {
    if (provenThrough is long proven) {
      return (proven, message.NarrowingUntil.GetValueOrDefault());
    }
    var seal = await coordinator.GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false);
    if (message.ChunkCount != 1 || (message.SinceSequence ?? 0) > seal) {
      return null;
    }
    return (seal, message.ComputedThrough.GetValueOrDefault());
  }

  /// <summary>#2865: whether the pin narrowing left at the seal still says all there is to say.</summary>
  private enum PinState {
    /// <summary>No pin at the seal: narrow as usual.</summary>
    None,
    /// <summary>The seal and this service's fold of the pinned position are as they were, and the pin is young.</summary>
    Holds,
    /// <summary>A pin at the seal, but the fold moved or the pin aged out: ask the pinned position alone first.</summary>
    Moved,
  }

  /// <summary>
  /// #2865: reads the pin narrowing left for the origin and judges it against the seal (<paramref name="from"/>), this
  /// service's fold of the pinned position and what its exclusions do there now, and the audit's maximum skip
  /// (<see cref="StreamIntegrityOptions.MaxAskSkipMinutes"/>; 0 or less never lets a pin hold). The origin's settled
  /// history below its head does not change without a new generation, which lowers the seal, so only this side can move
  /// the answer: a repair that landed, a position filled, an event excluded or a mark settled.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.SealPin.cs</tests>
  private static async Task<PinState> _pinAtAsync(
      IServiceProvider services, IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      long from, CancellationToken cancellationToken) {
    var pin = await coordinator.IntegrityGetSealPinAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false);
    if (pin is null || pin.Seal != from) {
      return PinState.None;
    }
    var young = options.MaxAskSkipMinutes > 0
      && _clock(services).GetUtcNow() - pin.PinnedAt < TimeSpan.FromMinutes(options.MaxAskSkipMinutes);
    var now = young ? await _foldAtAsync(services, coordinator, options, message, from, cancellationToken).ConfigureAwait(false) : null;
    return now is not null && now with { PinnedAt = pin.PinnedAt } == pin ? PinState.Holds : PinState.Moved;
  }

  /// <summary>
  /// #2865: this service's fold of the one position <paramref name="position"/> of the origin's lane, over the whole
  /// consumed surface, as a pin; null when the engine cannot fold a window.
  /// </summary>
  private static async Task<IntegritySealPin?> _foldAtAsync(
      IServiceProvider services, IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      long position, CancellationToken cancellationToken) {
    var folded = await coordinator.ComputeTypeDigestsWindowedAsync(
      message.OriginServiceId, ConsumedMessageTypes.EventTypeNames(services), position, position + 1,
      TimeSpan.FromMinutes(options.AuditSettleWindowMinutes), cancellationToken).ConfigureAwait(false);
    if (folded is null) {
      return null;
    }
    long lo = 0, hi = 0, count = 0;
    foreach (var digest in folded.Digests) {
      lo ^= digest.DigestLo;
      hi ^= digest.DigestHi;
      count += digest.EventCount;
    }
    // #2588: and what this service's exclusions do there, so a mark excluded, unexcluded or settled there moves the pin.
    var (exclusionLo, exclusionHi, exclusionCount) = await IntegrityExclusionAdjustment
      .FingerprintAtAsync(services, message.OriginServiceId, position, cancellationToken).ConfigureAwait(false);
    return new IntegritySealPin(position, lo, hi, count, exclusionLo, exclusionHi, exclusionCount, _clock(services).GetUtcNow());
  }

  /// <summary>
  /// #2865: the first unproven position is pinned: everything below it is sealed, and it is not. Logged, and kept with this
  /// service's fold of it, so the next audit narrows again only when something there moved.
  /// </summary>
  private async Task _pinAsync(
      IServiceProvider services, IWorkCoordinator coordinator, StreamIntegrityOptions options, IntegrityManifest message,
      long position, CancellationToken cancellationToken) {
    LogFirstUnprovenPinned(logger, message.OriginServiceName, position);
    if (await _foldAtAsync(services, coordinator, options, message, position, cancellationToken).ConfigureAwait(false) is { } pin) {
      await coordinator.IntegrityRecordSealPinAsync(message.OriginServiceId, pin, cancellationToken).ConfigureAwait(false);
    }
  }

  private static TimeProvider _clock(IServiceProvider services) => services.GetService<TimeProvider>() ?? TimeProvider.System;

  /// <summary>
  /// The type-level ask the scheduled audit makes, over the whole consumed surface, for the window <paramref name="ask"/>
  /// names. Directed or not at all: false, and
  /// nothing sent, without the origin's request address or this service's own transport, serializer, identity or topic.
  /// </summary>
  private static async Task<bool> _askTypeWindowAsync(
      IServiceProvider services, StreamIntegrityOptions options, IntegrityManifest message, TypeWindowAsk ask,
      CancellationToken cancellationToken) {
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var topic = IntegrityRepairSupport.ResolveRepairTopic(options, services);
    var originRequestTopic = services.GetService<IntegrityGapTracker>()?.GetRequestTopic(message.OriginServiceId);
    if (transport is null || serializer is null || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(topic)
        || string.IsNullOrEmpty(originRequestTopic)) {
      return false;
    }
    var absorbed = ConsumedMessageTypes.AbsorbedNamespaces(services);
    var consumed = ConsumedMessageTypes.EventTypeNames(services);
    // #2816: the seal this service holds on the origin, which a walk past an unverified window has not moved.
    var sealedThrough = await services.GetRequiredService<IWorkCoordinator>()
      .GetIntegritySealAsync(message.OriginServiceId, cancellationToken).ConfigureAwait(false);
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new RequestIntegrityManifest {
      // #2365: a follow-up ask carries the comparison's trace link, so its answer joins the same trace.
      RequestId = TrackedGuid.New(),
      TraceParent = IntegrityTracing.CurrentTraceParent,
      RequesterService = requester,
      Topic = topic,
      // The same ask the scheduled audit makes: the whole consumed surface, type level.
      EventTypes = consumed,
      EventNamespaces = absorbed.Count > 0 ? absorbed : null,
      Level = ManifestLevel.Types,
      Windowed = true,
      // #2927: read as asked when the origin aligns it to its epoch grid.
      AlignsToEpochs = true,
      SinceSequence = ask.Since,
      UntilSequence = ask.Until,
      WindowNumber = ask.Window,
      WindowWidthHint = ask.WidthHint,
      AuditPositionsWalked = ask.PositionsWalked,
      NarrowingUntil = ask.NarrowingUntil,
      ConsumerSealedThrough = sealedThrough,
      // #2262: the answer passed the generation guard, so its generation is the one recorded.
      KnownOriginGeneration = message.OriginGeneration,
      RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(message.OriginServiceName, IntegrityPairSide.Consumer, consumed),
    }, new IntegrityWireAddress(message.OriginServiceName, originRequestTopic, null), cancellationToken).ConfigureAwait(false);
    return true;
  }

  /// <summary>Type-level table reads, falling back to the recompute when the table has no rows: either
  /// nothing was received (recompute is equally empty, cheap) or the provider lacks the digest
  /// table (the DIM default returns empty; the recompute is the honest source).</summary>
  /// <remarks>Type level only. The stream-level compare reads its table and falls back to the
  /// chunk-bounded fold itself (#453), because a whole-store stream recompute is the shape that
  /// memory-killed consumers.</remarks>
  private static async Task<IReadOnlyList<StreamDigest>> _typeDigestsWithFallbackAsync(
      IWorkCoordinator coordinator, Guid originServiceId, List<string> types, TimeSpan settle,
      CancellationToken cancellationToken) {
    var table = await coordinator.GetTypeDigestsAsync(originServiceId, types, cancellationToken).ConfigureAwait(false);
    if (table.Count > 0) {
      return table;
    }
    return await coordinator.ComputeTypeDigestsAsync(originServiceId, types, settle, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The bulk half of #80-C's range-bounded backfill: ONE state-only redelivery of a whole
  /// (tenant, type) window — no stream list, because the deficit spans more streams than the
  /// per-stream path can drip through in any reasonable number of cycles. State-only is
  /// load-bearing: backfilled history builds state and never re-fires trigger receptors.
  /// </summary>
  /// <summary>
  /// The control-plane essentials an outbound integrity request publishes with, taken as a unit so
  /// the "is the infrastructure here at all?" question is answered once, by the caller that already
  /// had to ask it, instead of being re-asked of the same provider and re-answered the same way.
  /// </summary>
  private sealed record ControlPlaneSender(
    ITransport Transport,
    IEnvelopeSerializer Serializer,
    IServiceInstanceProvider? InstanceProvider,
    string Requester,
    string Topic);

  /// <summary>The control-plane essentials of this scope, or null when any is missing: no transport, serializer,
  /// service name or reply topic, so nothing can be asked.</summary>
  private static ControlPlaneSender? _resolveSender(IServiceProvider services, StreamIntegrityOptions options) {
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var topic = IntegrityRepairSupport.ResolveRepairTopic(options, services);
    return transport is null || serializer is null || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(topic)
      ? null
      : new ControlPlaneSender(transport, serializer, instanceProvider, requester, topic);
  }

  // Sent only once the caller found the origin's request address, so the tracker holds it.
  private static async Task _sendBulkBackfillRequestAsync(
      IServiceProvider services, StreamIntegrityOptions options, ControlPlaneSender sender,
      IntegrityManifest manifest, string? tenantScope, string eventType,
      CancellationToken cancellationToken) {
    var (transport, serializer, _, requester, topic) = sender;
    var originRequestTopic = services.GetRequiredService<IntegrityGapTracker>().GetRequestTopic(manifest.OriginServiceId)!;

    var (fromSequence, toSequence) = IntegrityRepairSupport.RedeliveryWindow(manifest);
    // #2365: the request's span, a child of this comparison; the origin's answer and the repair join it.
    var requestId = (Guid)TrackedGuid.New();
    using var span = IntegrityTracing.StartRepairRequest(IntegrityTracing.KIND_INLINE, manifest.OriginServiceName, requestId);
    var link = IntegrityTracing.LinkFrom(span, requestId);
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new RequestRedeliveryCommand {
      TenantScope = tenantScope,
      EventTypes = [eventType],
      // No stream filter: the whole type's window backfills; a stream list IS the drip this
      // path exists to skip. The origin's pump pages the selection and caps bytes per bundle.
      StreamIds = null,
      RequesterService = requester,
      Topic = topic,
      // Same [since, until) → exclusive-floor/inclusive-ceiling mapping as the per-stream
      // repair; the bulk ask stays bounded to the window that disagreed.
      FromCommitSequence = fromSequence,
      ToCommitSequence = toSequence,
      StateOnly = true,
      AcceptsStreamSpanningBundles = true,
      RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(manifest.OriginServiceName, IntegrityPairSide.Consumer, [eventType]),
      RequestId = link.RequestId,
      TraceParent = link.TraceParent,
    }, new IntegrityWireAddress(manifest.OriginServiceName, originRequestTopic, null), cancellationToken).ConfigureAwait(false);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "One repair request: where it is answered (services, options, manifest), what it asks for (tenant, type, streams, named events) and its cancellation. A request object would only restate these fields.")]
  private async Task _sendRepairRequestAsync(
      IServiceProvider services, StreamIntegrityOptions options,
      IntegrityManifest manifest, string? tenantScope, string eventType, List<Guid> streamIds, List<Guid>? eventIds,
      CancellationToken cancellationToken) {
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var topic = IntegrityRepairSupport.ResolveRepairTopic(options, services);
    if (transport is null || serializer is null || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(topic)) {
      return;   // report already published; the repair rides the next cycle when infra exists.
    }
    // Directed or not at all: without the origin-carried request address the ONLY other topic on
    // hand is the requester's own — publishing there fanned the request out to every service on
    // the shared topic (and back to the requester itself), which is how a repair loop became an
    // all-to-all flood. The origin's next checkpoint teaches the address; the ledger's backoff
    // re-offers the repair then.
    var originRequestTopic = services.GetService<IntegrityGapTracker>()?.GetRequestTopic(manifest.OriginServiceId);
    if (string.IsNullOrEmpty(originRequestTopic)) {
      LogRepairSkippedNoOriginTopic(logger, manifest.OriginServiceName, eventType, streamIds.Count);
      return;
    }

    var (fromSequence, toSequence) = IntegrityRepairSupport.RedeliveryWindow(manifest);
    // #2365: the request's span, a child of this comparison; the origin's answer and the repair join it.
    var requestId = (Guid)TrackedGuid.New();
    using var span = IntegrityTracing.StartRepairRequest(IntegrityTracing.KIND_INLINE, manifest.OriginServiceName, requestId);
    var link = IntegrityTracing.LinkFrom(span, requestId);
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(new RequestRedeliveryCommand {
      TenantScope = tenantScope,
      EventTypes = [eventType],
      StreamIds = streamIds,
      EventIds = eventIds,
      RequesterService = requester,
      Topic = topic,
      // #80-C range-bounded backfill: a deficit found comparing a WINDOW is a deficit in that
      // window: the origin re-ships the slice, not the streams' whole history. [since, until)
      // maps to the command's exclusive-floor / inclusive-ceiling pair; legacy (unwindowed)
      // manifests leave both null, the pre-existing whole-history semantics.
      FromCommitSequence = fromSequence,
      ToCommitSequence = toSequence,
      AcceptsStreamSpanningBundles = true,
      RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(manifest.OriginServiceName, IntegrityPairSide.Consumer, [eventType]),
      RequestId = link.RequestId,
      TraceParent = link.TraceParent,
    }, new IntegrityWireAddress(manifest.OriginServiceName, originRequestTopic, streamIds[0]), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Running per-(tenant, type) totals so divergence is logged once per bucket instead of once per
  /// stream. Hundreds of near-identical lines cost real work on the thread that owes the liveness
  /// probe an answer, and bury the signal an operator is actually looking for.
  /// </summary>
  private sealed class DivergenceTally {
    public int Count;
    public long OriginTotal;
    public long LocalTotal;
    public bool AnyAutoRepair;
    public Guid SampleStreamId;
  }

  [LoggerMessage(EventId = 54, Level = LogLevel.Warning,
    Message = "AUDIT divergence: {EventType} (tenant {TenantScope}) — {DivergentStreams} stream(s) vs origin " +
              "'{OriginServiceName}' (e.g. {SampleStreamId}); origin {OriginTotal}, local {LocalTotal} " +
              "(autoRepair={AutoRepairRequested})")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source-generated method: the parameter list mirrors the structured log template's placeholders and cannot be grouped without losing structured-logging semantics.")]
  static partial void LogDivergence(ILogger logger, string eventType, string? tenantScope, int divergentStreams,
    Guid sampleStreamId, string originServiceName, long originTotal, long localTotal, bool autoRepairRequested);

  [LoggerMessage(EventId = 57, Level = LogLevel.Warning,
    Message = "AUDIT divergence reports capped for origin '{OriginServiceName}': {DivergentStreams} divergent, " +
              "{Reported} reported. The remainder stays unhealed in the ledger and is re-offered next comparison.")]
  static partial void LogDivergenceReportsCapped(ILogger logger, string originServiceName, int divergentStreams,
    int reported);

  [LoggerMessage(EventId = 55, Level = LogLevel.Warning,
    Message = "AUDIT type-level mismatch vs origin '{OriginServiceName}': drilling down to stream level for " +
              "{DrillDownCount} of {MismatchedCount} mismatched type(s)")]
  static partial void LogDrillDown(ILogger logger, int drillDownCount, int mismatchedCount, string originServiceName);

  [LoggerMessage(EventId = 56, Level = LogLevel.Information,
    Message = "Repair request to '{OriginServiceName}' withheld ({EventType}, {StreamCount} stream(s)) — " +
              "no origin-carried request address yet; the origin's next checkpoint teaches it")]
  static partial void LogRepairSkippedNoOriginTopic(ILogger logger, string originServiceName, string eventType, int streamCount);

  [LoggerMessage(EventId = 58, Level = LogLevel.Information,
    Message = "Drill-down to '{OriginServiceName}' withheld ({TypeCount} type(s)) — " +
              "no origin-carried request address yet; the origin's next checkpoint teaches it")]
  static partial void LogDrillDownSkippedNoOriginTopic(ILogger logger, string originServiceName, int typeCount);

  [LoggerMessage(EventId = 59, Level = LogLevel.Warning,
    Message = "Windowed manifest from '{OriginServiceName}' skipped — this engine cannot fold the manifest's " +
              "window, and comparing incomparable ranges would alarm on phantoms")]
  static partial void LogWindowedCompareUnsupported(ILogger logger, string originServiceName);

  [LoggerMessage(EventId = 60, Level = LogLevel.Information,
    Message = "Integrity seal vs origin '{OriginServiceName}' advanced through sequence {Through} — " +
              "the window audited clean and complete; future audits start here")]
  static partial void LogSealAdvanced(ILogger logger, string originServiceName, long through);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': the window [{Since}, {Through}) above the seal audited clean and is " +
              "kept beside it; the seal takes it once everything below it is verified (#3051)")]
  static partial void LogVerifiedAboveSealKept(ILogger logger, string originServiceName, long since, long through);

  [LoggerMessage(EventId = 81, Level = LogLevel.Information,
    Message = "Integrity audit vs origin '{OriginServiceName}': the origin capped the window at sequence {Through}; " +
              "asked for window {Window} of this audit from there")]
  static partial void LogCappedWindowContinued(ILogger logger, string originServiceName, long through, int window);

  [LoggerMessage(EventId = 85, Level = LogLevel.Information,
    Message = "Integrity seal vs origin '{OriginServiceName}': the first unproven position lies in [{From}, {Until}); " +
              "asked for [{From}, {End}) on its own, so the history below it can be sealed (#2865)")]
  static partial void LogNarrowedTowardFirstUnproven(ILogger logger, string originServiceName, long from, long end, long until);

  [LoggerMessage(EventId = 86, Level = LogLevel.Information,
    Message = "Integrity seal vs origin '{OriginServiceName}' holds at sequence {Position}: every position below it is " +
              "proven and it is not; it is repaired or excluded like any other difference (#2865)")]
  static partial void LogFirstUnprovenPinned(ILogger logger, string originServiceName, long position);

  [LoggerMessage(EventId = 90, Level = LogLevel.Information,
    Message = "Integrity seal vs origin '{OriginServiceName}': the first unproven position lies in [{From}, {Until}), inside " +
              "one of the origin's sealed epochs ({Width} wide), which no narrower window can compare; the seal stays at the " +
              "epoch until it matches (#2927)")]
  static partial void LogNarrowingStoppedAtEpoch(ILogger logger, string originServiceName, long from, long until, long width);

  /// <summary>
  /// Logs why the seal stays at a sealed epoch and returns the stop's reason; #3321: both name the excluded events when they
  /// are among what the epoch lacks.
  /// </summary>
  private string _logStoppedAtEpoch(string originServiceName, long from, long until, long width, ExcludedCause excluded) {
    if (excluded.Any) {
      LogNarrowingStoppedAtEpochByExcludedEvents(logger, originServiceName, from, until, width, excluded.Counted, excluded.OverBound);
      return IntegritySealStops.EXCLUDED_EVENTS;
    }
    LogNarrowingStoppedAtEpoch(logger, originServiceName, from, until, width);
    return IntegritySealStops.SEALED_EPOCH;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Integrity seal vs origin '{OriginServiceName}': the first unproven position lies in [{From}, {Until}), inside " +
              "one of the origin's sealed epochs ({Width} wide), which is short here, and events an operator excluded as unknown " +
              "to the origin are among what it lacks: digests proved the origin still counts {Counted} of them there, now taken " +
              "out of its answer, and in {OverBound} bucket(s) the search over them stopped at " +
              "Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxPairs. The seal stays at the epoch until the rest of the " +
              "difference is settled (#3321)")]
  static partial void LogNarrowingStoppedAtEpochByExcludedEvents(ILogger logger, string originServiceName, long from, long until, long width,
    int counted, int overBound);

  [LoggerMessage(EventId = 88, Level = LogLevel.Information,
    Message = "Integrity vs origin '{OriginServiceName}': stream {StreamId} counted a superseding key of {EventType} twice, " +
              "its carried copy and a newer one; the key is now recorded carried and counted once (#2865)")]
  static partial void LogDoubleCountedSlotResolved(ILogger logger, Guid streamId, string eventType, string originServiceName);

  [LoggerMessage(EventId = 87, Level = LogLevel.Debug,
    Message = "Integrity seal vs origin '{OriginServiceName}' still holds at sequence {Position}: nothing this service holds " +
              "there changed since it was pinned, so the window is not narrowed again (#2865)")]
  static partial void LogPinHolds(ILogger logger, string originServiceName, long position);

  [LoggerMessage(EventId = 82, Level = LogLevel.Debug,
    Message = "Integrity audit vs origin '{OriginServiceName}': the origin capped the window at sequence {Through}, " +
              "but its request address is not known yet; the next scheduled audit continues from the seal")]
  static partial void LogCappedWindowNotContinued(ILogger logger, string originServiceName, long through);

  [LoggerMessage(EventId = 83, Level = LogLevel.Information,
    Message = "Integrity audit vs origin '{OriginServiceName}': walked {Windows} window(s) this audit, through sequence " +
              "{Through}, which spends its budget (MaxAuditWindowsPerAudit windows of MaxAuditWindowSequences positions); " +
              "the next audit continues from the seal")]
  static partial void LogAuditWindowBudgetSpent(ILogger logger, string originServiceName, int windows, long through);

  [LoggerMessage(EventId = 61, Level = LogLevel.Information,
    Message = "Origin '{OriginServiceName}' history generation changed to {Generation} — a legitimate " +
              "rewrite of its history below the seal; the seal fell to the rewrite point (or to the start when the origin " +
              "could not say how far the rewrite reached), this comparison round skipped, the audit re-verifying from there at once")]
  static partial void LogGenerationChanged(ILogger logger, string originServiceName, long generation);

  [LoggerMessage(EventId = 62, Level = LogLevel.Debug,
    Message = "Manifest chunk from '{OriginServiceName}' ({DigestCount} digest(s)) skipped — a comparison " +
              "is already in flight, and queued chunks hold their payloads in memory; its buckets re-audit next cycle")]
  static partial void LogCompareBusySkipped(ILogger logger, string originServiceName, int digestCount);

  [LoggerMessage(EventId = 63, Level = LogLevel.Information,
    Message = "AUDIT following resume cursor (page {Page}) from '{OriginServiceName}' — the window has more stream pages")]
  static partial void LogCursorFollowed(ILogger logger, int page, string originServiceName);

  [LoggerMessage(EventId = 64, Level = LogLevel.Information,
    Message = "AUDIT cursor-following capped at {PagesFollowed} page(s) for '{OriginServiceName}' — " +
              "the next audit's drill-down of the window resumes where this walk stopped")]
  static partial void LogCursorFollowCapped(ILogger logger, string originServiceName, int pagesFollowed);

  [LoggerMessage(EventId = 65, Level = LogLevel.Debug,
    Message = "AUDIT cursor-follow to '{OriginServiceName}' skipped — no origin request topic learned yet")]
  static partial void LogCursorFollowSkippedNoOriginTopic(ILogger logger, string originServiceName);

  [LoggerMessage(EventId = 67, Level = LogLevel.Warning,
    Message = "AUDIT Deferred {Deferred} new deficit bucket(s) from '{OriginServiceName}' instead of adding them to the " +
              "paced repair drain: {ByCap} past the per-comparison admission ceiling of {AdmissionCeiling}, {ByBacklog} past the backlog bound; " +
              "drain backlog {Backlog}. They stay divergent and a later audit re-detects them once the drain has made room.")]
  static partial void LogRepairAdmissionDeferred(ILogger logger, int deferred, string originServiceName, int byCap,
    int admissionCeiling, int byBacklog, string backlog);

  [LoggerMessage(EventId = 66, Level = LogLevel.Warning,
    Message = "AUDIT bulk backfill requested: {EventType} (tenant {TenantScope}) — {Deficit} event(s) missing " +
              "vs origin '{OriginServiceName}' in the audited window; ONE state-only range-bounded redelivery replaces the per-stream drip")]
  static partial void LogBulkBackfillRequested(ILogger logger, string eventType, string? tenantScope, long deficit, string originServiceName);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Re-armed {Count} type lane(s) of '{OriginServiceName}' that repair gave up on for another window, for the window through {ComputedThrough} this comparison found short (#2723)")]
  private static partial void LogTypeLanesRearmed(ILogger logger, int count, string originServiceName, long computedThrough);

  [LoggerMessage(EventId = 68, Level = LogLevel.Information,
    Message = "AUDIT {Count} windowed stream bucket(s) from '{OriginServiceName}' left undecided: this service holds some " +
              "of their events without the origin's commit sequence, so the window cannot confirm a deficit. None is " +
              "recorded or repaired; the full-history comparison decides those streams.")]
  static partial void LogUnplacedBuckets(ILogger logger, int count, string originServiceName);

  /// <summary>
  /// #2927: this service's own events at or below the floors the answer announced (of <paramref name="streams"/>, or every
  /// announced stream for a type-level answer), folded over the answer's window as the compared folds are; null when the
  /// answer announced none that applies, or the engine cannot fold them (the surplus then stays visible).
  /// </summary>
  /// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.CutFloors.cs</tests>
  private static async Task<IntegrityCutPrefix?> _cutPrefixAsync(
      IWorkCoordinator coordinator, IntegrityManifest message, List<Guid>? streams, TimeSpan settle,
      CancellationToken cancellationToken) {
    var floors = message.CutFloors?.Where(f => streams?.Contains(f.StreamId) != false).ToList();
    if (floors is not { Count: > 0 }) {
      return null;
    }
    // A windowed answer carries its bounds; one over the whole history carries neither, and the prefix is the history's.
    return await coordinator.ComputeCutPrefixDigestsAsync(
      message.OriginServiceId, floors, message.SinceSequence, message.ComputedThrough, settle,
      cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// #2927: leaves the cut prefix out of the compared folds: each bucket's fold without the prefix's part of it (per
  /// (tenant, type) for a type-level comparison), and a bucket the prefix was all of removed. A prefix part with no fold
  /// is nothing the comparison counted.
  /// </summary>
  private static void _leaveOut(
      Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest> folds, IReadOnlyList<StreamDigest>? prefix,
      bool typeLevel) {
    foreach (var part in typeLevel ? _byType(prefix ?? []) : prefix ?? []) {
      var key = (part.TenantScope, part.EventType, part.StreamId);
      if (!folds.TryGetValue(key, out var fold)) {
        continue;
      }
      if (IntegrityDigestMath.Without(fold, part) is { } left) {
        folds[key] = left;
      } else {
        folds.Remove(key);
      }
    }
  }

  /// <summary>#2927: per-stream prefix parts rolled up per (tenant, type), as a type-level fold rolls up its streams.</summary>
  private static IEnumerable<StreamDigest> _byType(IReadOnlyList<StreamDigest> prefix) =>
    prefix.GroupBy(p => (p.TenantScope, p.EventType)).Select(g => new StreamDigest {
      TenantScope = g.Key.TenantScope,
      EventType = g.Key.EventType,
      StreamId = Guid.Empty,
      DigestLo = g.Aggregate(0L, (x, p) => x ^ p.DigestLo),
      DigestHi = g.Aggregate(0L, (x, p) => x ^ p.DigestHi),
      EventCount = g.Sum(p => p.EventCount),
      IdLo = g.Aggregate((long?)0L, (x, p) => x ^ p.IdLo),
      IdHi = g.Aggregate((long?)0L, (x, p) => x ^ p.IdHi),
    });

  /// <summary>
  /// #3265: the folds, per (tenant, type), of the events this service carries unplaced from the manifest's origin (cut
  /// before their positions were known), keyed like the local fold, for the types whose placed fold disagrees with the
  /// origin's. Nothing is read when every bucket agrees.
  /// </summary>
  private static async Task<Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest>> _carriedUnplacedByBucketAsync(
      IWorkCoordinator coordinator, IntegrityManifest message,
      Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest> localByBucket,
      TimeSpan settle, CancellationToken cancellationToken) {
    var types = message.Digests
      .Where(o => !localByBucket.TryGetValue((o.TenantScope, o.EventType, o.StreamId), out var mine)
        || mine.DigestLo != o.DigestLo || mine.DigestHi != o.DigestHi)
      .Select(o => o.EventType).Distinct(StringComparer.Ordinal).ToList();
    if (types.Count == 0) {
      return [];
    }
    var carried = await coordinator.ComputeCarriedUnplacedDigestsAsync(message.OriginServiceId, types, settle, cancellationToken)
      .ConfigureAwait(false);
    return carried.ToDictionary(d => (d.TenantScope, d.EventType, d.StreamId));
  }

  /// <summary>
  /// #3321: the (tenant, type) buckets of a type-level window that this service holds fewer events of than the origin counts,
  /// and of which it excluded an event the origin answered unknown. Nothing is read when the origin says the window is not
  /// one epoch wide: the search decides one epoch only, and a wider window narrows to it.
  /// </summary>
  private static async Task<HashSet<(string Tenant, string Type)>> _shortWithUnknownExclusionsAsync(
      IWorkCoordinator coordinator, IntegrityManifest message,
      Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest> localByBucket, CancellationToken cancellationToken) {
    var span = message.ComputedThrough.GetValueOrDefault() - message.SinceSequence.GetValueOrDefault();
    if ((message.EpochWidth ?? span) != span) {
      return [];
    }
    var lacking = message.Digests
      .Where(o => (localByBucket.GetValueOrDefault((o.TenantScope, o.EventType, o.StreamId))?.EventCount ?? 0) < o.EventCount)
      .ToList();
    return lacking.Count == 0
      ? []
      : [.. await coordinator.IntegrityBucketsWithUnknownExclusionsAsync(message.OriginServiceId, lacking, cancellationToken).ConfigureAwait(false)];
  }

  /// <summary>#3265: a bucket's held fold with its carried, unplaced events folded in, as the held-subset search reads them.</summary>
  private static StreamDigest _withCarried(StreamDigest? held, StreamDigest carried) => carried with {
    DigestLo = (held?.DigestLo ?? 0) ^ carried.DigestLo,
    DigestHi = (held?.DigestHi ?? 0) ^ carried.DigestHi,
    EventCount = (held?.EventCount ?? 0) + carried.EventCount,
  };

  /// <summary>
  /// #2102: the folds of the events this service holds from the manifest's origin without the origin's commit
  /// sequence, keyed like the local fold, for the buckets whose placed fold disagrees with the origin's. Nothing is read
  /// when every bucket agrees; otherwise one read, bounded by the disagreeing buckets' streams (stream level) or the
  /// origin's sequence-less rows of the disagreeing types (type level).
  /// </summary>
  private static async Task<Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest>> _unsequencedByBucketAsync(
      IWorkCoordinator coordinator, IntegrityManifest message,
      Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest> localByBucket,
      TimeSpan settle, CancellationToken cancellationToken) {
    var disagreeing = message.Digests
      .Where(o => !localByBucket.TryGetValue((o.TenantScope, o.EventType, o.StreamId), out var mine)
        || mine.DigestLo != o.DigestLo || mine.DigestHi != o.DigestHi)
      .ToList();
    if (disagreeing.Count == 0) {
      return [];
    }
    var types = disagreeing.Select(d => d.EventType).Distinct(StringComparer.Ordinal).ToList();
    IReadOnlyList<Guid>? streams = message.Level == ManifestLevel.Types
      ? null
      : [.. disagreeing.Select(d => d.StreamId).Distinct()];
    var held = await coordinator.ComputeUnsequencedReceivedDigestsAsync(
      message.OriginServiceId, types, streams, settle, cancellationToken).ConfigureAwait(false);
    return held.ToDictionary(d => (d.TenantScope, d.EventType, d.StreamId));
  }
}

/// <summary>
/// Registers the Phase A manifest receptors with <see cref="IReceptorRegistry"/> at startup — the
/// same runtime-registration rationale as every framework receptor in this assembly.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The registrar never logs. It receives the logger for the receptor it constructs and hands it straight over, so the category names the type that actually writes the entries.")]
internal sealed class IntegrityManifestReceptorRegistrar(
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    ILogger<IntegrityManifestRequestReceptor> requestLogger,
    ILogger<IntegrityManifestReceptor> manifestLogger) : IHostedService {

  public Task StartAsync(CancellationToken cancellationToken) {
    var registry = services.GetService<IReceptorRegistry>();
    // INullDefault, not null: every framework dependency resolves now, so "no registry" arrives as
    // the turnkey default rather than as an absent service. Registering into it throws by design,
    // which would take the whole host down on a service that simply declares no receptors.
    if (registry is null or INullDefault) {
      return Task.CompletedTask;
    }
    // Deferred at every stage: answering and comparing manifests run on the maintainer's integrity delivery drain (#2001).
    registry.RegisterIntegrityReceptor(new IntegrityManifestRequestReceptor(scopeFactory, requestLogger), services, scopeFactory);
    registry.RegisterIntegrityReceptor(new IntegrityManifestReceptor(scopeFactory, manifestLogger), services, scopeFactory);
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
