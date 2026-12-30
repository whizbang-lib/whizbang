// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3321: a sealed epoch short by events an operator excluded that the origin answered unknown but still counts. The bucket is
/// sent to the held-subset search, which proves them by digest; when the seal still stops at the epoch, its line and the
/// recorded reason name the excluded events, which nothing else reports.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <docs>resilience/integrity-exclusions#an-excluded-event-the-origin-still-counts</docs>
public partial class IntegrityManifestReceptorTests {
  private const string EXCLUDED_TYPE = "Contracts.TypeX";

  /// <summary>An answer for the origin's sealed epoch [100, 200), which this side holds one event of <see cref="EXCLUDED_TYPE"/> of.</summary>
  private static IntegrityManifest _epochAnswer(AuditCoordinator coordinator, params StreamDigest[] digests) {
    coordinator.Seal = 100;
    coordinator.WindowedTypeResult = new WindowedDigestResult { Digests = [_typeDigest(EXCLUDED_TYPE, 0x1, 0x1, 1)], ComputedThrough = 200 };
    return _manifest(coordinator, [.. digests], ManifestLevel.Types) with {
      SinceSequence = 100,
      ComputedThrough = 200,
      ChunkCount = 1,
      EpochWidth = 100,
      EpochSealedEnd = 1_000,
    };
  }

  [Test]
  [Arguments("tenant-a")]
  [Arguments(null)]
  public async Task WindowedType_ExcludedEventsTheOriginStillCounts_AreSearchedForInAShortEpoch_AndTheSealAdvancesAsync(string? tenant) {
    var logger = new CapturingLogger<IntegrityManifestReceptor>();
    var (coordinator, transport, _, receptor) = _heldFixture(logger: logger);
    coordinator.UnknownExclusionBuckets = [(tenant ?? "", EXCLUDED_TYPE)];
    coordinator.SubsetOutcomes = [new HeldSubsetOutcome(tenant ?? "", EXCLUDED_TYPE, "placed", 2, Candidates: 40, Deficit: 2, Excluded: 2)];
    var answer = _epochAnswer(coordinator, _typeDigest(EXCLUDED_TYPE, 0x7, 0x7, 3) with { TenantScope = tenant });
    coordinator.WindowedTypeResult = coordinator.WindowedTypeResult! with { Digests = [_typeDigest(EXCLUDED_TYPE, 0x1, 0x1, 1) with { TenantScope = tenant }] };

    await receptor.HandleAsync(answer);

    await Assert.That(coordinator.SubsetSearches.Single().Buckets.Single().EventType).IsEqualTo(EXCLUDED_TYPE);
    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(200L).Because("the excluded events are the difference, and are out of the answer now");
    await Assert.That(transport.Published).IsEmpty().Because("nothing is missing here: nothing is asked for");
    await Assert.That(logger.Entries.Select(e => e.Message).Single(m => m.Contains("still counts them", StringComparison.Ordinal)))
      .Contains("2 excluded event(s) of Contracts.TypeX").And.Contains("[100, 200)");
  }

  [Test]
  public async Task WindowedType_WhenTheEpochStaysUnmatched_TheStopNamesTheExcludedEventsAsync() {
    var logger = new CapturingLogger<IntegrityManifestReceptor>();
    var (coordinator, _, _, receptor) = _heldFixture(logger: logger);
    coordinator.UnknownExclusionBuckets = [("tenant-a", EXCLUDED_TYPE), ("tenant-a", "Contracts.TypeY"), ("tenant-a", "Contracts.TypeZ")];
    coordinator.SubsetOutcomes = [
      new HeldSubsetOutcome("tenant-a", EXCLUDED_TYPE, "placed", 2, Candidates: 40, Deficit: 2, Excluded: 2),
      new HeldSubsetOutcome("tenant-a", "Contracts.TypeY", HeldSubsetOutcome.SEARCH_OVER_BOUND, 0, Candidates: 900, Deficit: 3),
      new HeldSubsetOutcome("tenant-a", "Contracts.TypeZ", "no-match", 0, Candidates: 1, Deficit: 1),
    ];

    await receptor.HandleAsync(_epochAnswer(coordinator, _typeDigest(EXCLUDED_TYPE, 0x7, 0x7, 3), _typeDigest("Contracts.TypeY", 0x8, 0x8, 3),
      _typeDigest("Contracts.TypeZ", 0x9, 0x9, 1)));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
    var (_, reason, from, until, _) = coordinator.SealStops.Single();
    await Assert.That((reason, from, until)).IsEqualTo((IntegritySealStops.EXCLUDED_EVENTS, 100L, 200L));
    await Assert.That(logger.Entries.Select(e => e.Message).Single(m => m.Contains("the first unproven position lies in [100, 200)", StringComparison.Ordinal)))
      .Contains("events an operator excluded as unknown").And.Contains("still counts 2 of them").And.Contains("in 1 bucket(s)")
      .Because("the line names the excluded events as the cause, those proven and those the search could not decide");
  }

  [Test]
  public async Task WindowedType_NoExcludedEventIsTheDifference_IsAPlainMismatch_ThatStillEscalatesAsync() {
    var (coordinator, transport, _, receptor) = _heldFixture(_bulkOptions);
    coordinator.UnknownExclusionBuckets = [("tenant-a", EXCLUDED_TYPE)];
    coordinator.SubsetOutcomes = [new HeldSubsetOutcome("tenant-a", EXCLUDED_TYPE, "no-match", 0, Candidates: 40, Deficit: 1_500)];

    await receptor.HandleAsync(_epochAnswer(coordinator, _typeDigest(EXCLUDED_TYPE, 0x7, 0x7, 1_501)));

    await Assert.That(coordinator.SubsetSearches.Count).IsEqualTo(1);
    await Assert.That(coordinator.SealStops.Single().Reason).IsEqualTo(IntegritySealStops.SEALED_EPOCH)
      .Because("no digest says an excluded event is the cause");
    await Assert.That(_redeliveries(transport).Count()).IsEqualTo(1)
      .Because("a large deficit is asked for in bulk whether or not the bucket was searched for excluded events first");
  }

  [Test]
  public async Task WindowedType_ExcludedEventsAreLookedForOnlyInShortBuckets_OfAWindowOneEpochWideAsync() {
    var (coordinator, _, _, receptor) = _heldFixture();
    coordinator.UnknownExclusionBuckets = [("tenant-a", EXCLUDED_TYPE)];
    var answer = _epochAnswer(coordinator, _typeDigest(EXCLUDED_TYPE, 0x7, 0x7, 1));

    await receptor.HandleAsync(answer);
    await Assert.That(coordinator.UnknownExclusionAsks).IsEmpty().Because("a bucket this side is not short in lacks nothing");

    await receptor.HandleAsync(answer with { Digests = [_typeDigest(EXCLUDED_TYPE, 0x7, 0x7, 3)], EpochWidth = 50 });
    await Assert.That(coordinator.UnknownExclusionAsks).IsEmpty().Because("a window wider than one epoch narrows to it first");

    await receptor.HandleAsync(answer with { Digests = [_typeDigest(EXCLUDED_TYPE, 0x7, 0x7, 3)], EpochWidth = null });
    await Assert.That(coordinator.UnknownExclusionAsks.Count).IsEqualTo(1)
      .Because("an origin that does not state its epochs is answered by the search itself, which decides whether the window is one");
  }
}
