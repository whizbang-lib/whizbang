// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// #3164: an operator without metrics can tell from the logs alone whether the data is verified. Each unhealthy pair gets
/// one line per interval at the configured level, naming where its seal stands, why it stops, what waits on it and where
/// the docs say what to do; a service whose every pair is healthy gets one Information line, so a quiet log is evidence of
/// health; a change of state is logged at once. The log states only numbers the gauges report.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/IntegrityHealthLog.cs</code-under-test>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
public class IntegrityHealthLogTests {
  private const int UNHEALTHY_PAIR = 31640;
  private const int UNHEALTHY_SERVICE = 31641;
  private const int ALL_HEALTHY = 31642;
  private const int PAIR_RECOVERED = 31643;
  private static readonly DateTimeOffset _start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

  private static (IntegrityHealthLog Log, CapturingLogger Logger) _log(Action<IntegrityHealthLogOptions>? configure = null) {
    var options = new StreamIntegrityOptions();
    configure?.Invoke(options.HealthLog);
    var logger = new CapturingLogger();
    return (new IntegrityHealthLog(Options.Create(options), logger), logger);
  }

  private static IntegrityHealthReport _healthy() {
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Healthy, "catalog")],
      ServiceFacts = [new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 0, IntegrityHealthReportTests.RecordedAt)],
    });
    return integrity.HealthReport(maintenance);
  }

  private static IntegrityHealthReport _unhealthy() {
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    return integrity.HealthReport(maintenance);
  }

  [Test]
  public async Task TheFirstReport_LogsOneLinePerUnhealthyPair_AtWarning_AndOneForTheServiceAsync() {
    var (log, logger) = _log();

    log.Observe(_unhealthy(), _start);

    var pairs = logger.Entries.Where(e => e.EventId == UNHEALTHY_PAIR).ToList();
    await Assert.That(pairs.Count).IsEqualTo(4).Because("four of the five pairs are not healthy, each for its own reason");
    await Assert.That(pairs.All(e => e.Level == LogLevel.Warning)).IsTrue();
    await Assert.That(logger.Entries.Count(e => e.EventId == UNHEALTHY_SERVICE)).IsEqualTo(1)
      .Because("the coverage gaps the audit recorded are the service's, not a pair's");
    await Assert.That(logger.Entries.Any(e => e.EventId == ALL_HEALTHY)).IsFalse();
    var pinned = pairs.Single(e => e.Message.Contains(IntegrityHealthReportTests.Pinned.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(pinned).Contains("'orders'");
    await Assert.That(pinned).Contains("stands at 51").Because("where the seal stands");
    await Assert.That(pinned).Contains("last checkpoint at 100").Because("against the origin's last checkpoint");
    await Assert.That(pinned).Contains("50 sequences unverified").Because("the unverified lag");
    await Assert.That(pinned).Contains("(pinned)");
    await Assert.That(pinned).Contains("2 unhealable and 3 exhausted");
    await Assert.That(pinned).Contains("7 events are held without the origin's position (0 awaiting an operator; ");
    await Assert.That(pinned).Contains("holds 12 streams from archiving");
    await Assert.That(pinned).Contains("3 coverage-gap streams");
    await Assert.That(pinned).Contains(IntegrityHealthReport.DOCS_LINK).Because("the line says where to read what to do");
    var epoch = pairs.Single(e => e.Message.Contains(IntegrityHealthReportTests.Epoch.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(epoch).Contains("inside one of the origin's sealed epochs");
    await Assert.That(epoch).Contains("(sealed_epoch)");
    await Assert.That(epoch).Contains("holds 100000 streams from archiving (capped: True)")
      .Because("a count that stopped at its cap says so: there are at least that many");
    var awaiting = pairs.Single(e => e.Message.Contains(IntegrityHealthReportTests.Awaiting.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(awaiting).Contains("(awaiting_operator)");
    var fact = pairs.Single(e => e.Message.Contains(IntegrityHealthReportTests.WithFact.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(fact).Contains($"the health fact '{IntegrityHealthReportTests.LEGACY_FACT}' is above zero");
    await Assert.That(fact).Contains($"{IntegrityHealthReportTests.LEGACY_FACT}=6");
  }

  [Test]
  public async Task AHeldEventsStop_IsNamedAsSuchAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") { StopReason = IntegritySealStops.HELD_EVENTS }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    await Assert.That(logger.Entries.Single().Message)
      .Contains("matches only with events held without the origin's position that could not be placed in it (held_events)");
  }

  /// <summary>
  /// #3293: an epoch whose answer came in more than one chunk and could not be certified is named as such, with what an
  /// operator can do about it.
  /// </summary>
  [Test]
  public async Task AnEpochAnswerOverOneChunkStop_IsNamedAsSuch_WithWhatToRaiseAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") { StopReason = IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var line = logger.Entries.Single().Message;
    await Assert.That(line).Contains("The seal stops because").And.Contains("(epoch_answer_over_one_chunk)");
    await Assert.That(line).Contains("more than one manifest chunk");
    await Assert.That(line).Contains("Whizbang:StreamIntegrity:MaxDigestsPerManifest")
      .Because("the line names the option an operator raises while the origin cannot send an answer the consumer assembles");
  }

  /// <summary>
  /// #3293: "the seal stops because" names only a recorded stop or a pin. A pair unhealthy for a fact alone says the fact
  /// makes it unhealthy and that no recorded stop holds the seal, so an operator does not chase a fact that stops nothing.
  /// </summary>
  [Test]
  public async Task AFactAlone_IsNotCalledWhatStopsTheSeal_ARecordedStopIsAsync() {
    var (log, logger) = _log();

    log.Observe(_unhealthy(), _start);

    var fact = logger.Entries.Single(e => e.Message.Contains(IntegrityHealthReportTests.WithFact.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(fact).DoesNotContain("The seal stops because");
    await Assert.That(fact).Contains($"No recorded stop holds the seal; the pair is unhealthy because the health fact '{IntegrityHealthReportTests.LEGACY_FACT}' is above zero");
    var awaiting = logger.Entries.Single(e => e.Message.Contains(IntegrityHealthReportTests.Awaiting.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(awaiting).Contains("No recorded stop holds the seal; the pair is unhealthy because events held");
    var stopped = logger.Entries.Single(e => e.Message.Contains(IntegrityHealthReportTests.Epoch.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(stopped).Contains("The seal stops because its first unproven position lies inside one of the origin's sealed epochs");
    var pinned = logger.Entries.Single(e => e.Message.Contains(IntegrityHealthReportTests.Pinned.ToString(), StringComparison.Ordinal)).Message;
    await Assert.That(pinned).Contains("The seal stops because repair gave up on a discrepancy at or above it (pinned)");
  }

  [Test]
  public async Task EligibleLegacyDuplicates_AreNamedAsSuch_AndPointAtClearingThemAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.WithFact, "orders") {
        Facts = [new IntegrityHealthFact(IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, 3, IntegrityHealthReportTests.RecordedAt)],
      }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var line = logger.Entries.Single(e => e.EventId == UNHEALTHY_PAIR).Message;
    await Assert.That(line).Contains("duplicates an operator can clear now").And.Contains("(legacy_child_eligible_duplicates)");
    await Assert.That(line).Contains(IntegrityHealthReport.LEGACY_DUPLICATES_DOCS_LINK)
      .Because("the line points at the docs section that says how to clear them (#3184)");
    await Assert.That(line).Contains("facts: legacy_child_eligible_duplicates=3").Because("the count is stated with the reason");
  }

  /// <summary>#3245: a held count this instance has not read is left blank in the line and said to be not read, never 0.</summary>
  [Test]
  public async Task AHeldCountNotReadYet_IsStatedAsNotRead_NeverAsZeroAsync() {
    var integrity = new StreamIntegrityMetrics(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") { StopReason = IntegritySealStops.SEALED_EPOCH }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var line = logger.Entries.Single(e => e.EventId == UNHEALTHY_PAIR).Message;
    await Assert.That(line).Contains("seal;  events are held without the origin's position ( awaiting an operator; a blank count was not read yet, never 0)")
      .Because("a count not read is left blank and said to be not read");
    await Assert.That(line).DoesNotContain("0 events are held").Because("a count not read is never stated as 0");
  }

  /// <summary>#3321: a seal stopped at an epoch short by excluded events names them, and the setting that bounds the search.</summary>
  [Test]
  public async Task ASealStoppedByExcludedEvents_NamesThemAsTheCauseAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") { StopReason = IntegritySealStops.EXCLUDED_EVENTS }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var line = logger.Entries.Single(e => e.EventId == UNHEALTHY_PAIR).Message;
    await Assert.That(line).Contains("The seal stops because").And.Contains("events an operator excluded as unknown to the origin")
      .And.Contains("HeldSubsetMaxPairs").And.Contains("(excluded_events)");
  }

  /// <summary>#3243: a held-subset search stopped at its work bound is named as such, with the setting that bounds it.</summary>
  [Test]
  public async Task AHeldSubsetSearchPastItsBound_IsNamedAsSuch_AndNamesTheSettingAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.WithFact, "orders") {
        Facts = [new IntegrityHealthFact(IntegrityHealthFacts.HELD_SUBSET_SEARCH_OVER_BOUND, 2, IntegrityHealthReportTests.RecordedAt)],
      }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var line = logger.Entries.Single(e => e.EventId == UNHEALTHY_PAIR).Message;
    await Assert.That(line).Contains("stopped at its work bound").And.Contains("HeldSubsetMaxPairs")
      .And.Contains("(held_subset_search_over_bound)");
    await Assert.That(line).Contains("facts: held_subset_search_over_bound=2").Because("the epochs stopped are counted with the reason");
  }


  /// <summary>
  /// #3266: a seal stopped at a sealed epoch whose surplus the origin answered it lost names the loss and the operator's
  /// reversible remedy, with the count from the fact's reading; and the fact alone is a reason of its own.
  /// </summary>
  [Test]
  public async Task EventsTheOriginLost_AreNamedWithTheOperatorsReversibleRemedy_WhateverStopsTheSealAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") {
          StopReason = IntegritySealStops.SEALED_EPOCH,
          Facts = [new IntegrityHealthFact("origin_lost_positioned_events", 502, IntegrityHealthReportTests.RecordedAt)],
        },
        new IntegrityPairHealth(IntegrityHealthReportTests.WithFact, "orders") {
          Facts = [new IntegrityHealthFact("origin_lost_positioned_events", 3, IntegrityHealthReportTests.RecordedAt)],
        },
      ],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var lines = logger.Entries.Where(e => e.EventId == UNHEALTHY_PAIR).Select(e => e.Message).ToList();
    var stopped = lines.Single(l => l.Contains("'billing'", StringComparison.Ordinal));
    var alone = lines.Single(l => l.Contains("'orders'", StringComparison.Ordinal));
    await Assert.That(stopped).Contains("(sealed_epoch)").And.Contains("the origin answered it no longer holds")
      .And.Contains("reversible exclusion path").And.Contains("stream-integrity#an-event-the-origin-lost")
      .And.Contains("facts: origin_lost_positioned_events=502")
      .Because("the stop says where the seal stands, the loss says why the epoch cannot match and what an operator does");
    await Assert.That(alone).Contains("reversible exclusion path").And.Contains("(origin_lost_positioned_events)")
      .And.DoesNotContain("; and ").Because("the loss named as the reason is not named twice");
  }

  /// <summary>#3266: an origin-lost fact recorded at zero says nothing was lost, so the line names no loss.</summary>
  [Test]
  public async Task AnOriginLostFactAtZero_NamesNoLossAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") {
        StopReason = IntegritySealStops.SEALED_EPOCH,
        Facts = [new IntegrityHealthFact("origin_lost_positioned_events", 0, IntegrityHealthReportTests.RecordedAt)],
      }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var line = logger.Entries.Single(e => e.EventId == UNHEALTHY_PAIR).Message;
    await Assert.That(line).Contains("(sealed_epoch)").And.DoesNotContain("no longer holds");
  }

  /// <summary>#3244: legacy children escalated to an operator are named as such, with what to read next.</summary>
  [Test]
  public async Task LegacyChildrenAwaitingAnOperator_AreNamedAsSuch_AndPointAtTheLegacyChildrenPageAsync() {
    var (integrity, _) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.WithFact, "orders") {
        Facts = [new IntegrityHealthFact("legacy_child_awaiting_operator", 2, IntegrityHealthReportTests.RecordedAt)],
      }],
    });
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(), _start);

    var line = logger.Entries.Single(e => e.EventId == UNHEALTHY_PAIR).Message;
    await Assert.That(line).Contains("were escalated to an operator, and no answer from the origin will change them")
      .And.Contains("(legacy_child_awaiting_operator)");
    await Assert.That(line).Contains(IntegrityHealthReport.LEGACY_DUPLICATES_DOCS_LINK);
  }

  [Test]
  public async Task WithinTheInterval_NothingRepeats_AndAtTheInterval_TheWholeReportIsLoggedAgainAsync() {
    var (log, logger) = _log();
    var report = _unhealthy();

    log.Observe(report, _start);
    var first = logger.Entries.Count;
    log.Observe(report, _start + TimeSpan.FromMinutes(59));
    await Assert.That(logger.Entries.Count).IsEqualTo(first).Because("an unchanged state is not repeated within the interval");

    log.Observe(report, _start + TimeSpan.FromHours(1));
    await Assert.That(logger.Entries.Count).IsEqualTo(2 * first)
      .Because("each interval states the whole picture again, so a log read later still shows it");
  }

  [Test]
  public async Task EveryPairHealthy_LogsOneInformationLineForTheService_SoAQuietLogIsEvidenceOfHealthAsync() {
    var (log, logger) = _log();

    log.Observe(_healthy(), _start);

    var entry = logger.Entries.Single();
    await Assert.That((entry.EventId, entry.Level)).IsEqualTo((ALL_HEALTHY, LogLevel.Information));
    await Assert.That(entry.Message).Contains("every origin pair is healthy");
    await Assert.That(entry.Message).Contains("01:00:00").Because("it says when to expect the next report");
  }

  [Test]
  public async Task TheServiceLines_SayWhatCoverageIsVerifiedAsync() {
    var unverified = new CoverageVerificationStatus { JudgedThrough = 40, PassStartedAt = _start, PassUrgent = true, PassEvents = 5, EstimatedEvents = 20 };
    var (log, logger) = _log();

    log.Observe(_healthy(), _start);
    log.Observe(_healthy() with { Coverage = unverified }, _start.AddHours(1));
    log.Observe(_unhealthy() with { Coverage = unverified }, _start.AddHours(2));

    await Assert.That(logger.Entries.Where(e => e.EventId == ALL_HEALTHY).Select(e => e.Message).First()).Contains("has not been audited yet");
    await Assert.That(logger.Entries.Where(e => e.EventId == ALL_HEALTHY).Select(e => e.Message).Last()).Contains("perspective coverage is NOT verified yet")
      .Because("no finding is not a proof, so the line that says all is healthy says what was not read (#3496)");
    await Assert.That(logger.Entries.Single(e => e.EventId == UNHEALTHY_SERVICE).Message).Contains("about 25% of the store");
  }

  [Test]
  public async Task APairThatTurnsUnhealthy_IsLoggedAtOnce_AndWhenItRecovers_SoIsThatAsync() {
    var (log, logger) = _log();
    log.Observe(_healthy(), _start);
    logger.Entries.Clear();
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(IntegrityHealthReportTests.Healthy, "catalog"),
        new IntegrityPairHealth(IntegrityHealthReportTests.Pinned, "orders") { ExhaustedBuckets = 1 },
      ],
    });

    log.Observe(integrity.HealthReport(maintenance), _start + TimeSpan.FromMinutes(10));
    await Assert.That(logger.Entries.ConvertAll(e => e.EventId)).IsEquivalentTo([UNHEALTHY_PAIR])
      .Because("healthy to unhealthy is news now, not at the next interval, and only the pair that changed is logged");

    logger.Entries.Clear();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(IntegrityHealthReportTests.Healthy, "catalog"),
        new IntegrityPairHealth(IntegrityHealthReportTests.Pinned, "orders"),
      ],
    });
    log.Observe(integrity.HealthReport(maintenance), _start + TimeSpan.FromMinutes(20));

    await Assert.That(logger.Entries.ConvertAll(e => e.EventId)).IsEquivalentTo([PAIR_RECOVERED, ALL_HEALTHY])
      .Because("and back: the pair that recovered, and the service whose every pair is healthy again");
    await Assert.That(logger.Entries[0].Message).Contains("'orders'");
    await Assert.That(logger.Entries[0].Message).Contains("stands at 51");
    await Assert.That(logger.Entries.All(e => e.Level == LogLevel.Information)).IsTrue();
  }

  [Test]
  public async Task WhileAnotherPairStaysUnhealthy_ARecoveryDoesNotClaimTheServiceHealthyAsync() {
    var (log, logger) = _log();
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(IntegrityHealthReportTests.Pinned, "orders") { UnhealableBuckets = 1 },
        new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") { StopReason = IntegritySealStops.SEALED_EPOCH },
      ],
    });
    log.Observe(integrity.HealthReport(maintenance), _start);
    logger.Entries.Clear();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [
        new IntegrityPairHealth(IntegrityHealthReportTests.Pinned, "orders"),
        new IntegrityPairHealth(IntegrityHealthReportTests.Epoch, "billing") { StopReason = IntegritySealStops.SEALED_EPOCH },
      ],
    });

    log.Observe(integrity.HealthReport(maintenance), _start + TimeSpan.FromMinutes(10));

    await Assert.That(logger.Entries.ConvertAll(e => e.EventId)).IsEquivalentTo([PAIR_RECOVERED]);
  }

  [Test]
  public async Task AServiceThatTurnsUnhealthy_IsLoggedAtOnceAsync() {
    var (log, logger) = _log();
    log.Observe(_healthy(), _start);
    logger.Entries.Clear();
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Healthy, "catalog")],
      ServiceFacts = [new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 5, IntegrityHealthReportTests.RecordedAt)],
    });

    log.Observe(integrity.HealthReport(maintenance), _start + TimeSpan.FromMinutes(10));

    var entry = logger.Entries.Single();
    await Assert.That((entry.EventId, entry.Level)).IsEqualTo((UNHEALTHY_SERVICE, LogLevel.Warning));
    await Assert.That(entry.Message).Contains("5 coverage-gap streams");
    await Assert.That(entry.Message).DoesNotContain("at least 5").Because("a completed lap's count is exact");
    await Assert.That(entry.Message).Contains(IntegrityHealthReport.DOCS_LINK);
  }

  [Test]
  public async Task AServiceWhoseCoverageLapIsInProgress_SaysTheCountIsAFloorAsync() {
    // #3294: mid-lap the coverage-gap count is what the lap has found so far, so the service has at least that many.
    var (log, logger) = _log();
    log.Observe(_healthy(), _start);
    logger.Entries.Clear();
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Healthy, "catalog")],
      ServiceFacts = [
        new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 100, IntegrityHealthReportTests.RecordedAt),
        new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS, 1, IntegrityHealthReportTests.RecordedAt),
      ],
    });
    var report = integrity.HealthReport(maintenance);

    log.Observe(report, _start + TimeSpan.FromMinutes(10));

    await Assert.That(report.CoverageGapStreamsAtLeast).IsTrue();
    await Assert.That(logger.Entries.Single().Message).Contains("at least 100 coverage-gap streams");
    await Assert.That(IntegrityHealthReport.FirstFactAboveZero(report.ServiceFacts)).IsEqualTo(IntegrityHealthFacts.COVERAGE_GAP_STREAMS)
      .Because("the flag orders after the count, so the count names the reason");
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      ServiceFacts = [
        new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 250, IntegrityHealthReportTests.RecordedAt),
        new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS, 0, IntegrityHealthReportTests.RecordedAt),
      ],
    });
    await Assert.That(integrity.HealthReport(maintenance).CoverageGapStreamsAtLeast).IsFalse()
      .Because("a completed lap records the flag at 0, and its count is exact");
  }

  [Test]
  public async Task AServiceThatRecovers_SaysSoAtOnce_AndAHealthyServiceRepeatsNothingWithinTheIntervalAsync() {
    var (log, logger) = _log();
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    integrity.UpdateIntegrityHealth(new IntegrityHealthReading {
      Reported = true,
      Pairs = [new IntegrityPairHealth(IntegrityHealthReportTests.Healthy, "catalog")],
      ServiceFacts = [new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 5, IntegrityHealthReportTests.RecordedAt)],
    });
    log.Observe(integrity.HealthReport(maintenance), _start);
    logger.Entries.Clear();

    log.Observe(_healthy(), _start + TimeSpan.FromMinutes(10));
    await Assert.That(logger.Entries.ConvertAll(e => e.EventId)).IsEquivalentTo([ALL_HEALTHY])
      .Because("a service whose own findings cleared is healthy again, and says so at once");

    logger.Entries.Clear();
    log.Observe(_healthy(), _start + TimeSpan.FromMinutes(20));
    await Assert.That(logger.Entries).IsEmpty().Because("an unchanged healthy state waits for the next interval");
  }

  [Test]
  public async Task AReportNotTaken_LogsNothing_AndChangesNothingAsync() {
    var (log, logger) = _log();
    log.Observe(_unhealthy(), _start);
    var logged = logger.Entries.Count;

    log.Observe(IntegrityHealthReport.NotReported, _start + TimeSpan.FromMinutes(10));
    log.Observe(_unhealthy(), _start + TimeSpan.FromMinutes(20));

    await Assert.That(logger.Entries.Count).IsEqualTo(logged)
      .Because("a tick whose read failed says nothing, and the next one finds nothing changed");
  }

  [Test]
  public async Task Disabled_LogsNothingAsync() {
    var (log, logger) = _log(o => o.Enabled = false);

    log.Observe(_unhealthy(), _start);
    log.Observe(_healthy(), _start + TimeSpan.FromHours(2));

    await Assert.That(logger.Entries).IsEmpty();
  }

  [Test]
  public async Task TheConfiguredLevel_AppliesToTheUnhealthyLinesAsync() {
    var (log, logger) = _log(o => o.Level = LogLevel.Error);

    log.Observe(_unhealthy(), _start);

    await Assert.That(logger.Entries.Where(e => e.EventId is UNHEALTHY_PAIR or UNHEALTHY_SERVICE).All(e => e.Level == LogLevel.Error))
      .IsTrue();
  }

  [Test]
  public async Task ALevelOfNone_SilencesTheUnhealthyLines_ButNotTheHealthyOneAsync() {
    var (log, logger) = _log(o => o.Level = LogLevel.None);

    log.Observe(_unhealthy(), _start);
    log.Observe(_healthy(), _start + TimeSpan.FromMinutes(10));

    await Assert.That(logger.Entries.ConvertAll(e => e.EventId)).IsEquivalentTo([ALL_HEALTHY])
      .Because("the level is the unhealthy lines' only; the healthy line stays Information");
  }

  [Test]
  public async Task AfterAReset_TheNextReportIsLoggedWholeAtOnceAsync() {
    var (log, logger) = _log();
    log.Observe(_unhealthy(), _start);
    var first = logger.Entries.Count;

    log.Reset();
    log.Observe(_unhealthy(), _start + TimeSpan.FromMinutes(10));

    await Assert.That(logger.Entries.Count).IsEqualTo(2 * first)
      .Because("an instance that takes the maintainer duty back states the whole picture, not only what changed");
  }

  [Test]
  public async Task TheArguments_AreCheckedAsync() {
    await Assert.That(() => new IntegrityHealthLog(null!, new CapturingLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new IntegrityHealthLog(Options.Create(new StreamIntegrityOptions()), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => _log().Log.Observe(null!, _start)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AddWhizbangWorkers_RegistersTheLog_TurnkeyAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging();
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetService<IntegrityHealthLog>()).IsNotNull()
      .Because("the report needs no wiring: AddWhizbang registers it, on by default");
    await Assert.That(provider.GetService<IntegrityHealthLog>()).IsSameReferenceAs(provider.GetService<IntegrityHealthLog>())
      .Because("what it logged outlives each maintenance tick's scope");
  }

  /// <summary>
  /// THE GUARD (#3164), for the log: every number a line states is a value some gauge reports for the line's origin, or
  /// for the service. A number the log computed itself would appear in no gauge and fail here.
  /// </summary>
  [Test]
  public async Task EveryNumberALineStates_IsAGaugesValueAsync() {
    var (integrity, maintenance) = IntegrityHealthReportTests.Readings();
    var gauges = GaugeValues.Read(integrity, maintenance);
    var (log, logger) = _log();

    log.Observe(integrity.HealthReport(maintenance), _start);
    log.Observe(_healthy(), _start + TimeSpan.FromHours(1));

    var service = GaugeValues.ValuesFor(gauges, null).Concat(GaugeValues.ValuesFor(gauges, Guid.Empty.ToString())).ToHashSet();
    foreach (var entry in logger.Entries) {
      var origin = entry.State.FirstOrDefault(kv => kv.Key == "OriginServiceId").Value?.ToString();
      HashSet<double> allowed = origin is null ? service : [.. GaugeValues.ValuesFor(gauges, origin).Concat(service)];
      foreach (var (key, value) in entry.State) {
        if (value is long or int or double) {
          await Assert.That(allowed).Contains(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture))
            .Because($"{key}={value} in event {entry.EventId} must be a gauge's value");
        }
      }
    }
  }

  internal sealed class CapturingLogger : ILogger<IntegrityHealthLog> {
    public List<(LogLevel Level, int EventId, string Message, IReadOnlyList<KeyValuePair<string, object?>> State)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, eventId.Id, formatter(state, exception),
        state as IReadOnlyList<KeyValuePair<string, object?>> ?? []));
  }
}
