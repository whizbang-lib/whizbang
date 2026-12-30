// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3215: how each integrity message is split when it does not fit the transport. Every part is strictly smaller than the
/// message, and is read correctly on its own by the addressee, on this release and on one before the split.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityWireRules.cs</code-under-test>
public class IntegrityWireRulesTests {
  // ===== manifest requests =====

  [Test]
  public async Task AnAskNamingStreams_IsAskedInHalves_EachForItsOwnStreamsAsync() {
    var ask = _ask() with { StreamIds = _ids(5) };

    var parts = IntegrityWireRules.SplitManifestRequest(ask)!;

    await Assert.That(parts.Count).IsEqualTo(2);
    await Assert.That(parts[0].StreamIds!.Concat(parts[1].StreamIds!)).IsEquivalentTo(ask.StreamIds!,
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(parts[0] with { StreamIds = ask.StreamIds }).IsEqualTo(ask)
      .Because("only the streams differ: each part is the same ask for its own streams");
  }

  [Test]
  public async Task AWholeHistoryTypeRecheck_IsAskedInHalvesOfItsTypes_EachWithItsOwnRulesAsync() {
    var rules = new RuleFingerprint {
      SemanticsVersion = 2,
      EligibilitySqlVersion = 1,
      Fingerprint = "all",
      Types = [new TypeRuleHash { Type = "Contracts.A", Hash = "ha" }, new TypeRuleHash { Type = "Contracts.B", Hash = "hb" },
        new TypeRuleHash { Type = "Contracts.C", Hash = "hc" }],
      Forms = [new RuleHashForm { SemanticsVersion = 1, Hashes = ["a1", "b1", "c1"] }, new RuleHashForm { SemanticsVersion = 3, Hashes = ["x"] }],
    };
    var ask = _ask() with {
      Level = ManifestLevel.Types,
      Windowed = false,
      Recheck = true,
      EventTypes = ["Contracts.A, Contracts", "Contracts.B, Contracts", "Contracts.C, Contracts"],
      RuleFingerprint = rules,
    };

    var parts = IntegrityWireRules.SplitManifestRequest(ask)!;

    await Assert.That(parts[0].EventTypes).IsEquivalentTo(["Contracts.A, Contracts"]);
    await Assert.That(parts[1].EventTypes).IsEquivalentTo(["Contracts.B, Contracts", "Contracts.C, Contracts"]);
    await Assert.That(parts[1].RuleFingerprint!.Types.Select(t => t.Type)).IsEquivalentTo(["Contracts.B", "Contracts.C"]);
    await Assert.That(parts[1].RuleFingerprint!.Forms[0].Hashes).IsEquivalentTo(["b1", "c1"])
      .Because("each other form keeps the hashes of the part's types, in the same order");
    await Assert.That(parts[1].RuleFingerprint!.Forms[1].Hashes).IsEquivalentTo(["x"])
      .Because("a form that does not line up with the types is carried as it came; the receiver leaves it out either way");
    await Assert.That(parts[1].RuleFingerprint!.Fingerprint).IsNotEqualTo("all")
      .Because("the fingerprint a halt report names is the part's own");
    await Assert.That(parts[0].RuleFingerprint!.ToRuleSet().TypeHashes).IsEquivalentTo(
      new Dictionary<string, string> { ["Contracts.A"] = "ha" });
  }

  [Test]
  public async Task ATypeRecheckWithoutRules_IsSplitWithoutRulesAsync() {
    var ask = _ask() with { Level = ManifestLevel.Types, Windowed = false, Recheck = true, EventTypes = ["A", "B"], RuleFingerprint = null };

    var parts = IntegrityWireRules.SplitManifestRequest(ask)!;

    await Assert.That(parts.All(p => p.RuleFingerprint is null)).IsTrue();
  }

  [Test]
  [Arguments(ManifestLevel.Types, true, false, 2)]    // an audit window: the seal reads its types whole
  [Arguments(ManifestLevel.Types, true, true, 2)]     // a windowed re-check (a verification): its window is one epoch
  [Arguments(ManifestLevel.Streams, false, true, 2)]  // a stream page walks its types with one cursor
  [Arguments(ManifestLevel.Types, false, true, 1)]    // one type: nothing left to split
  public async Task AnyOtherAsk_IsIndivisibleAsync(ManifestLevel level, bool windowed, bool recheck, int types) {
    var ask = _ask() with { Level = level, Windowed = windowed, Recheck = recheck, EventTypes = [.. Enumerable.Range(0, types).Select(i => $"T{i}")] };

    await Assert.That(IntegrityWireRules.SplitManifestRequest(ask)).IsNull();
    await Assert.That(IntegrityWireRules.SplitManifestRequest(ask with { StreamIds = _ids(1) })).IsNull();
  }

  // ===== manifest answers =====

  [Test]
  public async Task AnAnswersStreamStarts_MoveToAnAnswerOfTheirOwn_AndTheDigestAnswerKeepsAnEmptyListAsync() {
    var starts = _starts(3);
    var answer = _answer() with { StreamStarts = starts };

    var parts = IntegrityWireRules.SplitManifest(answer)!;

    await Assert.That(parts[0]).IsEqualTo(answer with { StreamStarts = parts[0].StreamStarts });
    await Assert.That(parts[0].StreamStarts).IsEmpty()
      .Because("the asker settles nothing from an empty list, where a missing field would read as an origin that cannot answer");
    await Assert.That(parts[1].StreamStarts).IsEquivalentTo(starts);
    await Assert.That(parts[1].Digests).IsEmpty();
    await Assert.That(parts[1].ComputedThrough).IsNull()
      .Because("no window: the asker settles the starts and compares nothing");
    await Assert.That((parts[1].RequestId, parts[1].RuleFingerprint, parts[1].ChunkCount, parts[1].Level))
      .IsEqualTo((answer.RequestId, answer.RuleFingerprint, 1, answer.Level));
  }

  [Test]
  public async Task AnAnswerOfStartsAlone_IsHalved_AndOneStartIsIndivisibleAsync() {
    var alone = IntegrityWireRules.SplitManifest(_answer() with { StreamStarts = _starts(5) })![1];

    var halves = IntegrityWireRules.SplitManifest(alone)!;
    var single = IntegrityWireRules.SplitManifest(halves[0])![0];

    await Assert.That(halves.Select(h => h.StreamStarts!.Count)).IsEquivalentTo([2, 3]);
    await Assert.That(IntegrityWireRules.SplitManifest(single)).IsNull();
  }

  [Test]
  public async Task TheProofOfWhatTheRequesterWrote_MovesToAnAnswerOfItsOwnAsync() {
    var lanes = new List<StreamDigest> { _digest() };
    var answer = _answer() with {
      StreamStarts = [],
      ReceivedFromRequester = _ids(4),
      RequesterLaneDigests = lanes,
      OriginOwnEventIds = _ids(2),
    };

    var parts = IntegrityWireRules.SplitManifest(answer)!;

    await Assert.That(parts[0]).IsEqualTo(answer with {
      ReceivedFromRequester = null,
      RequesterLaneDigests = null,
      OriginOwnEventIds = null,
      StreamStarts = parts[0].StreamStarts,
    });
    await Assert.That((parts[1].ReceivedFromRequester, parts[1].RequesterLaneDigests, parts[1].OriginOwnEventIds))
      .IsEqualTo((answer.ReceivedFromRequester, answer.RequesterLaneDigests, answer.OriginOwnEventIds));
    await Assert.That(parts[1].StreamStarts).IsEmpty();
    await Assert.That(parts[1].Digests).IsEmpty();
  }

  [Test]
  public async Task AProofAlone_HalvesWhatWasReceived_KeepingTheLanesWithTheirOwnEventsAsync() {
    var alone = IntegrityWireRules.SplitManifest(_answer() with {
      ReceivedFromRequester = _ids(4),
      RequesterLaneDigests = [_digest()],
      OriginOwnEventIds = _ids(2),
    })![1];

    var halves = IntegrityWireRules.SplitManifest(alone)!;
    var lanesOnly = IntegrityWireRules.SplitManifest(_answer() with { RequesterLaneDigests = [_digest()] })![1];

    await Assert.That(halves[0].ReceivedFromRequester!.Count).IsEqualTo(2);
    await Assert.That(halves[0].RequesterLaneDigests).IsNotNull();
    await Assert.That(halves[1].RequesterLaneDigests).IsNull();
    await Assert.That(halves[1].OriginOwnEventIds).IsNull();
    await Assert.That(IntegrityWireRules.SplitManifest(halves[0] with { ReceivedFromRequester = _ids(1) })).IsNull();
    await Assert.That(IntegrityWireRules.SplitManifest(lanesOnly)).IsNull()
      .Because("the lanes and the origin's own events of them travel together");
  }

  [Test]
  public async Task AStreamLevelPage_IsHalved_EachWithTheFloorsAndUncomparableStreamsOfItsOwnStreamsAsync() {
    var digests = Enumerable.Range(0, 4).Select(_ => _digest()).ToList();
    var answer = _answer() with {
      Level = ManifestLevel.Streams,
      Digests = digests,
      ChunkCount = 1,
      CutFloors = [new StreamCutFloor(digests[0].StreamId, 3), new StreamCutFloor(digests[3].StreamId, 4)],
      UncomparableStreamIds = [digests[1].StreamId],
    };

    var parts = IntegrityWireRules.SplitManifest(answer)!;

    await Assert.That(parts.Select(p => p.ChunkCount)).IsEquivalentTo([2, 2])
      .Because("more than one chunk: the asker compares each and certifies, or judges silence from, neither");
    await Assert.That(parts[0].CutFloors!.Single().StreamId).IsEqualTo(digests[0].StreamId);
    await Assert.That(parts[1].CutFloors!.Single().StreamId).IsEqualTo(digests[3].StreamId);
    await Assert.That(parts[0].UncomparableStreamIds).IsEquivalentTo([digests[1].StreamId]);
    await Assert.That(parts[1].UncomparableStreamIds).IsNull();
  }

  [Test]
  public async Task AStreamLevelPageWithoutFloors_IsHalvedWithoutThemAsync() {
    var answer = _answer() with { Level = ManifestLevel.Streams, Digests = [_digest(), _digest()] };

    var parts = IntegrityWireRules.SplitManifest(answer)!;

    await Assert.That(parts.All(p => p.CutFloors is null && p.UncomparableStreamIds is null)).IsTrue();
  }

  [Test]
  public async Task ATypeLevelAnswersFloors_AreHalved_ThenLeftOut_BeforeItsDigestsAreSplitAsync() {
    var answer = _answer() with {
      Digests = [_digest(), _digest()],
      CutFloors = [new StreamCutFloor(TrackedGuid.New(), 1), new StreamCutFloor(TrackedGuid.New(), 2), new StreamCutFloor(TrackedGuid.New(), 3)],
    };

    var fewer = IntegrityWireRules.SplitManifest(answer)!.Single();
    var none = IntegrityWireRules.SplitManifest(fewer with { CutFloors = [answer.CutFloors![0]] })!.Single();
    var halves = IntegrityWireRules.SplitManifest(none)!;

    await Assert.That(fewer.CutFloors).IsEquivalentTo([answer.CutFloors[0]])
      .Because("a floor left out only holds the seal, never masks a gap; the digests still answer in one chunk");
    await Assert.That(none.CutFloors).IsNull();
    await Assert.That(halves.Select(h => (h.Digests.Count, h.ChunkCount, h.CutFloors is null))).IsEquivalentTo([(1, 2, true), (1, 2, true)])
      .Because("last of all, a type-level answer is halved: it compares, though it does not seal");
    await Assert.That(IntegrityWireRules.SplitManifest(halves[0])).IsNull();
  }

  /// <summary>
  /// #3293: a chunk of an answer in several chunks names the answer and its place in it; halved further to fit the
  /// transport, its two parts would both claim that place. Neither names the answer, so they compare but can never complete
  /// it, and the window is not certified from a part (it records its own seal stop instead).
  /// </summary>
  [Test]
  public async Task ATypeLevelChunkThatNamesItsAnswer_IsHalvedIntoPartsThatNameNone_SoNoPartCompletesItAsync() {
    var answer = _answer() with { Digests = [_digest(), _digest()], ChunkCount = 3, AnswerId = TrackedGuid.New(), ChunkIndex = 1, AnswerDigestCount = 6 };

    var halves = IntegrityWireRules.SplitManifest(answer)!;

    await Assert.That(halves.Select(h => (h.AnswerId, h.ChunkIndex, h.ChunkCount))).IsEquivalentTo([((Guid?)null, (int?)null, 4), (null, null, 4)]);
    await Assert.That(halves.All(h => h.AnswerDigestCount == 6)).IsTrue().Because("the parts still say how large the answer was");
  }

  // ===== origin positions =====

  [Test]
  public async Task AnOriginPositionAsk_IsHalved_EachWithTheHeldEventsUnderItsOwnPrefixesAsync() {
    var asked = _ids(4);
    HeldEvent HeldUnder(Guid id, int child) =>
      new(Guid.Parse(id.ToString("N")[..20] + child.ToString("D12", System.Globalization.CultureInfo.InvariantCulture)), "Contracts.Child");
    var held = new List<HeldEvent> { HeldUnder(asked[0], 1), HeldUnder(asked[1], 2), HeldUnder(asked[3], 3), HeldUnder(asked[3], 4) };
    var ask = new RequestOriginPositions {
      RequesterService = "consumer-a",
      Topic = "inbox",
      EventIds = asked,
      RequestId = TrackedGuid.New(),
      TypeRenderings = ["T, A"],
      HeldUnderAskedPrefixes = held,
    };

    var parts = IntegrityWireRules.SplitOriginPositionRequest(ask)!;

    await Assert.That(parts[0].EventIds).IsEquivalentTo(asked.Take(2));
    await Assert.That(parts[0].HeldUnderAskedPrefixes).IsEquivalentTo(held.Take(2))
      .Because("an origin places a composite's children only by its whole held set, so each half carries its own prefixes'");
    await Assert.That(parts[1].HeldUnderAskedPrefixes).IsEquivalentTo(held.Skip(2));
    await Assert.That(parts.All(p => p.RequestId == ask.RequestId && p.TypeRenderings == ask.TypeRenderings)).IsTrue();
  }

  [Test]
  public async Task AnOriginPositionAskWithoutHeldEvents_IsHalved_AndOneEventIsIndivisibleAsync() {
    var ask = new RequestOriginPositions { RequesterService = "c", Topic = "t", EventIds = _ids(3) };

    var parts = IntegrityWireRules.SplitOriginPositionRequest(ask)!;

    await Assert.That(parts.Select(p => p.EventIds.Count)).IsEquivalentTo([1, 2]);
    await Assert.That(parts.All(p => p.HeldUnderAskedPrefixes is null)).IsTrue();
    await Assert.That(IntegrityWireRules.SplitOriginPositionRequest(parts[0])).IsNull();
  }

  [Test]
  public async Task AnOriginPositionsAnswer_IsHalvedAcrossItsListsInOrder_NeitherHalfEmptyAsync() {
    var answer = new OriginPositionsAnswer {
      OriginServiceId = TrackedGuid.New(),
      RequestId = TrackedGuid.New(),
      AnswersStreamVersions = true,
      Positions = [new OriginPosition(TrackedGuid.New(), 1)],
      NotYetStamped = _ids(1),
      Unknown = _ids(2),
    };

    var parts = IntegrityWireRules.SplitOriginPositionsAnswer(answer)!;

    await Assert.That((parts[0].Positions.Count, parts[0].NotYetStamped.Count, parts[0].Unknown.Count)).IsEqualTo((1, 1, 0));
    await Assert.That((parts[1].Positions.Count, parts[1].NotYetStamped.Count, parts[1].Unknown.Count)).IsEqualTo((0, 0, 2));
    await Assert.That(parts.All(p => p.RequestId == answer.RequestId && p.AnswersStreamVersions)).IsTrue();
    await Assert.That(IntegrityWireRules.SplitOriginPositionsAnswer(answer with { Positions = [], NotYetStamped = [], Unknown = _ids(1) })).IsNull();
  }

  [Test]
  public async Task AnOriginPositionsAnswerOfUnknownsAlone_IsHalvedAsync() {
    var answer = new OriginPositionsAnswer { OriginServiceId = TrackedGuid.New(), Unknown = _ids(3) };

    var parts = IntegrityWireRules.SplitOriginPositionsAnswer(answer)!;

    await Assert.That(parts.Select(p => p.Unknown.Count)).IsEquivalentTo([1, 2]);
  }

  /// <summary>#3345: each half names only its own events' held positions, and only its own unknowns as purged.</summary>
  [Test]
  public async Task ThePurgeFieldsOfAnAskAndItsAnswer_GoWithTheirEvents_WhenHalvedAsync() {
    var asked = _ids(4);
    var stream = TrackedGuid.New().Value;
    var ask = new RequestOriginPositions {
      RequesterService = "c",
      Topic = "t",
      EventIds = asked,
      HeldPositions = [.. asked.Select((id, i) => new HeldPosition(id, stream, i + 1))],
    };
    var answer = new OriginPositionsAnswer { OriginServiceId = TrackedGuid.New(), Unknown = asked, Purged = [asked[1], asked[2]] };

    var asks = IntegrityWireRules.SplitOriginPositionRequest(ask)!;
    var answers = IntegrityWireRules.SplitOriginPositionsAnswer(answer)!;

    await Assert.That(asks[0].HeldPositions!.Select(h => h.EventId)).IsEquivalentTo(asked.Take(2));
    await Assert.That(asks[1].HeldPositions!.Select(h => h.EventId)).IsEquivalentTo(asked.Skip(2));
    await Assert.That(answers[0].Purged).IsEquivalentTo([asked[1]]);
    await Assert.That(answers[1].Purged).IsEquivalentTo([asked[2]]);
    await Assert.That(IntegrityWireRules.SplitOriginPositionsAnswer(answer with { Purged = null })!.All(a => a.Purged is null)).IsTrue();
    await Assert.That(IntegrityWireRules.SplitOriginPositionRequest(ask with { HeldPositions = null })!.All(a => a.HeldPositions is null)).IsTrue();
  }

  // ===== dispatch =====

  [Test]
  public async Task Split_DispatchesOnTheMessage_AndRedeliveryRequestsAndCheckpointsAreIndivisibleAsync() {
    await Assert.That(IntegrityWireRules.Split(_ask() with { StreamIds = _ids(2) })!.Count).IsEqualTo(2);
    await Assert.That(IntegrityWireRules.Split(_answer() with { StreamStarts = _starts(1) })!.Count).IsEqualTo(2);
    await Assert.That(IntegrityWireRules.Split(new RequestOriginPositions { RequesterService = "c", Topic = "t", EventIds = _ids(2) })!.Count)
      .IsEqualTo(2);
    await Assert.That(IntegrityWireRules.Split(new OriginPositionsAnswer { OriginServiceId = Guid.Empty, Unknown = _ids(2) })!.Count)
      .IsEqualTo(2);
    await Assert.That(IntegrityWireRules.Split(new RequestRedeliveryCommand { RequesterService = "c", Topic = "t", EventIds = _ids(500) }))
      .IsNull();
  }

  [Test]
  public async Task NullArgumentsAreRefusedAsync() {
    await Assert.That(() => IntegrityWireRules.SplitManifestRequest(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => IntegrityWireRules.SplitManifest(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => IntegrityWireRules.SplitOriginPositionRequest(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => IntegrityWireRules.SplitOriginPositionsAnswer(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => IntegrityWireRules.RulesFor(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => IntegrityWireRules.RulesFor(_ask().RuleFingerprint!, null!)).Throws<ArgumentNullException>();
  }

  // ── helpers ────────────────────────────────────────────────────────────────

  private static RequestIntegrityManifest _ask() => new() {
    RequesterService = "consumer-a",
    Topic = "consumer-a.inbox",
    EventTypes = ["Contracts.A, Contracts"],
    Level = ManifestLevel.Streams,
    Windowed = true,
    RequestId = TrackedGuid.New(),
    RuleFingerprint = new RuleFingerprint { SemanticsVersion = 1, EligibilitySqlVersion = 1, Fingerprint = "f" },
  };

  private static IntegrityManifest _answer() {
    var origin = TrackedGuid.New().Value;
    return new IntegrityManifest {
      ManifestStreamId = origin,
      OriginServiceId = origin,
      OriginServiceName = "origin-a",
      Level = ManifestLevel.Types,
      Digests = [_digest()],
      ComputedThrough = 900,
      SinceSequence = 0,
      ChunkCount = 1,
      WindowNumber = 2,
      RequestId = TrackedGuid.New(),
      RuleFingerprint = new RuleFingerprint { SemanticsVersion = 1, EligibilitySqlVersion = 1, Fingerprint = "f" },
      TraceParent = "00-trace",
    };
  }

  private static StreamDigest _digest() => new() {
    EventType = "Contracts.A",
    StreamId = TrackedGuid.New(),
    DigestLo = 1,
    DigestHi = 2,
    EventCount = 3,
  };

  private static List<Guid> _ids(int count) => [.. Enumerable.Range(0, count).Select(_ => TrackedGuid.New().Value)];

  private static List<StreamStartAnswer> _starts(int count) => [.. _ids(count).Select(id => new StreamStartAnswer(id, 2, null))];
}
