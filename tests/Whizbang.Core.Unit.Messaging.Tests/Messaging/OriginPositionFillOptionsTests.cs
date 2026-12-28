// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2544: filling missing origin positions is on by default and bound from <c>Whizbang:StreamIntegrity:OriginPositionFill</c>;
/// a bound below its floor fails host start naming the key. Its request and answer are control-plane traffic.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/OriginPositions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamIntegrityOptionsValidator.cs</code-under-test>
public class OriginPositionFillOptionsTests {
  [Test]
  public async Task OriginPositionFill_IsOnByDefault_WithTheDocumentedBoundsAsync() {
    var fill = new StreamIntegrityOptions().OriginPositionFill;

    await Assert.That(fill.Enabled).IsTrue().Because("turnkey: a service that configures nothing fills what it lacks");
    await Assert.That(fill.BatchSize).IsEqualTo(500);
    await Assert.That(fill.MaxBatchesPerCycle).IsEqualTo(10);
    await Assert.That(fill.LapPause).IsEqualTo(TimeSpan.FromMinutes(30));
    await Assert.That(fill.UnknownRecheckAfter).IsEqualTo(TimeSpan.FromDays(1))
      .Because("an unknown answer is asked once more a day later, so an origin that learns the position later still fills it (#2701)");
    await Assert.That(fill.UnknownAnswersBeforeResolution).IsEqualTo(3)
      .Because("an event answered unknown three times is resolved, so its window can decide (#2818)");
    await Assert.That(fill.UnknownAnswersBeforePlacement).IsEqualTo(1)
      .Because("a digest proves where a held event belongs, so one answer that the origin cannot place it is enough (#3343)");
    await Assert.That(fill.UnknownRecheckBackoffFactor).IsEqualTo(2.0)
      .Because("past the bound the wait between asks doubles with each unknown answer, never a daily re-ask (#3015)");
    await Assert.That(fill.CatchUpBacklog).IsEqualTo(10_000L)
      .Because("twenty batches of one origin still waiting is a backlog the base budget drains too slowly (#2817)");
    await Assert.That(fill.CatchUpMaxBatchesPerCycle).IsEqualTo(400)
      .Because("a catching-up cycle sends what drains the backlog within the target, at most this many requests (#2862)");
    await Assert.That(fill.CatchUpTarget).IsEqualTo(TimeSpan.FromHours(2))
      .Because("a large backlog drains in hours, not days (#2862)");
    await Assert.That(fill.CatchUpMaxPendingRewinds).IsEqualTo(1_000)
      .Because("a cycle catches up only while fewer than a thousand perspective rewinds wait for the drain (#3008)");
    await Assert.That(fill.MaxRowsReadPerBatch).IsEqualTo(2_000)
      .Because("a batch reads past held rows it does not ask about, four times its size at most (#2862)");
    await Assert.That(fill.PlaceVerified).IsTrue()
      .Because("events an origin purged before it kept positions settle by verified placement without an operator (#2979)");
    await Assert.That(fill.MaxPlacementAsksPerCycle).IsEqualTo(10)
      .Because("a cycle sends at most ten proof or verification asks (#2979)");
    await Assert.That(fill.StreamVersionBatchesPerCycle).IsEqualTo(10)
      .Because("the requests for origin stream versions have a budget of their own, the size of the positions' (#2994)");
    await Assert.That(fill.PlacedChildReaskMaxRowsRead).IsEqualTo(2_000)
      .Because("one placed-child re-ask reads at most as many held events as a position batch does, whatever the identity backlog");
    await Assert.That(fill.UnannouncedOriginWarnAfter).IsEqualTo(TimeSpan.FromDays(7))
      .Because("#3070: an origin that never announced it names ids is named to an operator after a week of unresolved rows");
    await Assert.That(fill.HeldSubsetMaxCandidates).IsEqualTo(24)
      .Because("#3071, #3075: a held subset is searched among at most 24 candidates of a bucket");
    await Assert.That(fill.HeldSubsetMaxCombinations).IsEqualTo(4096)
      .Because("#3071, #3075: a held subset search evaluates at most 4,096 combinations a bucket");
    await Assert.That(fill.HeldSubsetMaxPairs).IsEqualTo(100_000)
      .Because("#3243: past those, a search by digest reads at most 100,000 pairs a bucket, about 450 held events, under 0.2 s");
    await Assert.That(fill.SurplusAskMaxEventsPerBucket).IsEqualTo(5_000)
      .Because("#3266: a sealed epoch's surplus bucket is asked about up to 5,000 events, one cycle's re-ask budget");
    await Assert.That(fill.ExcludePurgedSurplus).IsTrue()
      .Because("#3345: events the origin proves it purged with their stream are excluded by rule (owner's decision)");
    await Assert.That(fill.PurgeEvidenceMargin).IsEqualTo(TimeSpan.FromHours(1))
      .Because("#3345: an event stored within an hour of the purge is not proven covered by it");
  }

  [Test]
  public async Task OriginPositionFill_BindsFromItsSectionAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamIntegrity:OriginPositionFill:Enabled"] = "false",
      ["Whizbang:StreamIntegrity:OriginPositionFill:BatchSize"] = "50",
      ["Whizbang:StreamIntegrity:OriginPositionFill:MaxBatchesPerCycle"] = "3",
      ["Whizbang:StreamIntegrity:OriginPositionFill:LapPause"] = "00:05:00",
      ["Whizbang:StreamIntegrity:OriginPositionFill:UnknownRecheckAfter"] = "02:00:00",
      ["Whizbang:StreamIntegrity:OriginPositionFill:UnknownAnswersBeforeResolution"] = "5",
      ["Whizbang:StreamIntegrity:OriginPositionFill:UnknownAnswersBeforePlacement"] = "4",
      ["Whizbang:StreamIntegrity:OriginPositionFill:UnknownRecheckBackoffFactor"] = "3.5",
      ["Whizbang:StreamIntegrity:OriginPositionFill:CatchUpBacklog"] = "250",
      ["Whizbang:StreamIntegrity:OriginPositionFill:CatchUpMaxBatchesPerCycle"] = "7",
      ["Whizbang:StreamIntegrity:OriginPositionFill:CatchUpTarget"] = "06:00:00",
      ["Whizbang:StreamIntegrity:OriginPositionFill:CatchUpMaxPendingRewinds"] = "25",
      ["Whizbang:StreamIntegrity:OriginPositionFill:MaxRowsReadPerBatch"] = "900",
      ["Whizbang:StreamIntegrity:OriginPositionFill:PlaceVerified"] = "false",
      ["Whizbang:StreamIntegrity:OriginPositionFill:MaxPlacementAsksPerCycle"] = "4",
      ["Whizbang:StreamIntegrity:OriginPositionFill:StreamVersionBatchesPerCycle"] = "4",
      ["Whizbang:StreamIntegrity:OriginPositionFill:PlacedChildReaskMaxRowsRead"] = "300",
      ["Whizbang:StreamIntegrity:OriginPositionFill:UnannouncedOriginWarnAfter"] = "2.00:00:00",
      ["Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxCandidates"] = "12",
      ["Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxCombinations"] = "500",
      ["Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxPairs"] = "2000",
      ["Whizbang:StreamIntegrity:OriginPositionFill:SurplusAskMaxEventsPerBucket"] = "40",
      ["Whizbang:StreamIntegrity:OriginPositionFill:ExcludePurgedSurplus"] = "false",
      ["Whizbang:StreamIntegrity:OriginPositionFill:PurgeEvidenceMargin"] = "00:20:00",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var fill = provider.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value.OriginPositionFill;

    await Assert.That(fill.Enabled).IsFalse();
    await Assert.That(fill.BatchSize).IsEqualTo(50);
    await Assert.That(fill.MaxBatchesPerCycle).IsEqualTo(3);
    await Assert.That(fill.LapPause).IsEqualTo(TimeSpan.FromMinutes(5));
    await Assert.That(fill.UnknownRecheckAfter).IsEqualTo(TimeSpan.FromHours(2));
    await Assert.That(fill.UnknownAnswersBeforeResolution).IsEqualTo(5);
    await Assert.That(fill.UnknownAnswersBeforePlacement).IsEqualTo(4);
    await Assert.That(fill.UnknownRecheckBackoffFactor).IsEqualTo(3.5);
    await Assert.That(fill.CatchUpBacklog).IsEqualTo(250L);
    await Assert.That(fill.CatchUpMaxBatchesPerCycle).IsEqualTo(7);
    await Assert.That(fill.CatchUpTarget).IsEqualTo(TimeSpan.FromHours(6));
    await Assert.That(fill.CatchUpMaxPendingRewinds).IsEqualTo(25);
    await Assert.That(fill.MaxRowsReadPerBatch).IsEqualTo(900);
    await Assert.That(fill.PlaceVerified).IsFalse();
    await Assert.That(fill.MaxPlacementAsksPerCycle).IsEqualTo(4);
    await Assert.That(fill.StreamVersionBatchesPerCycle).IsEqualTo(4);
    await Assert.That(fill.PlacedChildReaskMaxRowsRead).IsEqualTo(300);
    await Assert.That(fill.UnannouncedOriginWarnAfter).IsEqualTo(TimeSpan.FromDays(2));
    await Assert.That(fill.HeldSubsetMaxCandidates).IsEqualTo(12);
    await Assert.That(fill.HeldSubsetMaxCombinations).IsEqualTo(500);
    await Assert.That(fill.HeldSubsetMaxPairs).IsEqualTo(2_000);
    await Assert.That(fill.SurplusAskMaxEventsPerBucket).IsEqualTo(40);
    await Assert.That(fill.ExcludePurgedSurplus).IsFalse();
    await Assert.That(fill.PurgeEvidenceMargin).IsEqualTo(TimeSpan.FromMinutes(20));
  }

  [Test]
  public async Task OriginPositionFill_BoundsBelowTheirFloor_FailNamingTheKeyAsync() {
    var options = new StreamIntegrityOptions {
      OriginPositionFill = {
        BatchSize = 0, MaxBatchesPerCycle = 0, LapPause = TimeSpan.Zero, UnknownRecheckAfter = TimeSpan.Zero,
        UnknownAnswersBeforeResolution = 0, UnknownAnswersBeforePlacement = 0, CatchUpBacklog = 0, CatchUpMaxBatchesPerCycle = 0,
        CatchUpTarget = TimeSpan.Zero, MaxRowsReadPerBatch = 0, MaxPlacementAsksPerCycle = 0, CatchUpMaxPendingRewinds = 0,
        PlacedChildReaskMaxRowsRead = 0, UnannouncedOriginWarnAfter = TimeSpan.Zero, HeldSubsetMaxCandidates = 0,
        HeldSubsetMaxCombinations = 0, HeldSubsetMaxPairs = 0, SurplusAskMaxEventsPerBucket = 0,
        PurgeEvidenceMargin = TimeSpan.Zero,
      },
    };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:BatchSize");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:MaxBatchesPerCycle");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:LapPause");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:UnknownRecheckAfter");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:UnknownAnswersBeforeResolution");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:UnknownAnswersBeforePlacement");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:CatchUpBacklog");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:CatchUpMaxBatchesPerCycle");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:CatchUpTarget");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:CatchUpMaxPendingRewinds");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:MaxRowsReadPerBatch");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:MaxPlacementAsksPerCycle");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:PlacedChildReaskMaxRowsRead");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:UnannouncedOriginWarnAfter");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxCandidates");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxCombinations");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxPairs");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:SurplusAskMaxEventsPerBucket");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:PurgeEvidenceMargin");
  }

  [Test]
  [Arguments(1.0)]
  [Arguments(0.5)]
  [Arguments(double.NaN)]
  [Arguments(double.PositiveInfinity)]
  public async Task OriginPositionFill_ABackoffFactorThatDoesNotGrowTheWait_FailsNamingTheKeyAsync(double factor) {
    var options = new StreamIntegrityOptions { OriginPositionFill = { UnknownRecheckBackoffFactor = factor } };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:UnknownRecheckBackoffFactor")
      .And.Contains("#3015");
  }

  [Test]
  public async Task OriginPositionFill_AFiniteBackoffFactorAboveOne_PassesAsync() {
    var options = new StreamIntegrityOptions { OriginPositionFill = { UnknownRecheckBackoffFactor = 1.5 } };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);

    await Assert.That(result.Succeeded).IsTrue();
  }

  /// <summary>
  /// #3086: an origin answers unknown for nearly everything once its unknown share reaches 90% over at least 1,000 answers
  /// (bound from <c>UnknownHeavyRatio</c> and <c>UnknownHeavyMinAnswers</c>). A share outside (0, 1] or a sample below one
  /// fails host start naming the key.
  /// </summary>
  [Test]
  public async Task OriginPositionFill_JudgesAnUnanswerableOrigin_AtNinetyPercentOverAThousandAnswers_AndBindsBothAsync() {
    var fill = new StreamIntegrityOptions().OriginPositionFill;
    await Assert.That(fill.UnknownHeavyRatio).IsEqualTo(0.9);
    await Assert.That(fill.UnknownHeavyMinAnswers).IsEqualTo(1000);

    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamIntegrity:OriginPositionFill:UnknownHeavyRatio"] = "0.75",
      ["Whizbang:StreamIntegrity:OriginPositionFill:UnknownHeavyMinAnswers"] = "50",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();
    var bound = provider.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value.OriginPositionFill;
    await Assert.That(bound.UnknownHeavyRatio).IsEqualTo(0.75);
    await Assert.That(bound.UnknownHeavyMinAnswers).IsEqualTo(50);
  }

  [Test]
  [Arguments(0.0)]
  [Arguments(1.5)]
  [Arguments(double.NaN)]
  public async Task OriginPositionFill_AnUnknownShareOutsideZeroToOne_AndASampleBelowOne_FailNamingTheKeysAsync(double ratio) {
    var options = new StreamIntegrityOptions { OriginPositionFill = { UnknownHeavyRatio = ratio, UnknownHeavyMinAnswers = 0 } };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:UnknownHeavyRatio");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:UnknownHeavyMinAnswers");
  }

  /// <summary>
  /// #3217: the walk asks ten requests on every maintenance tick, at most 200 wait for their answers to be filled, and one
  /// whose answer never came stops counting after four hours; each is bound from its key, and a bound below its floor
  /// fails host start naming the key. Zero requests a tick is allowed: it leaves the walk to the gated pass.
  /// </summary>
  [Test]
  public async Task OriginPositionFill_TheWalksTickBudget_ItsOutstandingBound_AndItsExpiry_HaveDefaults_BindAndAreCheckedAsync() {
    var fill = new StreamIntegrityOptions().OriginPositionFill;
    await Assert.That(fill.WalkBatchesPerTick).IsEqualTo(10)
      .Because("the walk asks on every tick as many requests as a pass's base budget");
    await Assert.That(fill.MaxOutstandingWalkAsks).IsEqualTo(200)
      .Because("at most 200 answers (100,000 events) wait for the gated drain to fill them");
    await Assert.That(fill.OutstandingWalkAskExpiry).IsEqualTo(TimeSpan.FromHours(4))
      .Because("a lost answer stops holding the bound after a busy round trip's worst case");

    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamIntegrity:OriginPositionFill:WalkBatchesPerTick"] = "0",
      ["Whizbang:StreamIntegrity:OriginPositionFill:MaxOutstandingWalkAsks"] = "35",
      ["Whizbang:StreamIntegrity:OriginPositionFill:OutstandingWalkAskExpiry"] = "01:30:00",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();
    var bound = provider.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value;
    await Assert.That(bound.OriginPositionFill.WalkBatchesPerTick).IsEqualTo(0);
    await Assert.That(bound.OriginPositionFill.MaxOutstandingWalkAsks).IsEqualTo(35);
    await Assert.That(bound.OriginPositionFill.OutstandingWalkAskExpiry).IsEqualTo(TimeSpan.FromMinutes(90));
    await Assert.That(new StreamIntegrityOptionsValidator().Validate(null, bound).Succeeded).IsTrue()
      .Because("no asks on the tick is a valid setting: the gated pass still asks");

    var below = new StreamIntegrityOptions {
      OriginPositionFill = { WalkBatchesPerTick = -1, MaxOutstandingWalkAsks = 0, OutstandingWalkAskExpiry = TimeSpan.Zero },
    };
    var result = new StreamIntegrityOptionsValidator().Validate(null, below);
    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:WalkBatchesPerTick");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:MaxOutstandingWalkAsks");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:OriginPositionFill:OutstandingWalkAskExpiry");
  }

  [Test]
  public async Task TheRequestAndItsAnswer_AreControlPlaneTrafficAsync() {
    await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(TypeNameFormatter.Format(typeof(RequestOriginPositions)))).IsTrue();
    await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(TypeNameFormatter.Format(typeof(OriginPositionsAnswer)))).IsTrue();
    var answer = new OriginPositionsAnswer { OriginServiceId = TrackedGuid.New().Value };
    await Assert.That(answer.Positions).IsEmpty();
    await Assert.That(answer.NotYetStamped).IsEmpty();
    await Assert.That(answer.Unknown).IsEmpty();
  }
}
