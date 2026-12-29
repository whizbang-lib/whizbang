// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2868: an origin places a composite child a receiver holds under the id it derived before #2266. The pre-#2266 id hashed
/// the type name as written (a receiver's versioned assembly-qualified name); the origin finds its own copy among the events
/// it wrote under the composite and answers with the copy whose recomputed id was asked.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/LegacyCompositeChildIds.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CompositeChildIdentity.cs</code-under-test>
[Category("Unit")]
public class LegacyCompositeChildIdsTests {
  private const string STORED = "System.String, System.Private.CoreLib";
  private static readonly Guid _composite = Guid.Parse("01939a1b-2c3d-7e4f-8a5b-6c7d8e9f0a1b");

  // The inbound command whose handling emitted the composite: what a real origin copy's first hop names as its cause.
  private static readonly Guid _command = Guid.Parse("01939a1a-0000-7000-9000-00000000c0de");

  // ── the pre-#2266 derivation ──────────────────────────────────────────

  [Test]
  public async Task LegacyForChild_HashesTheNameAsWritten_InTheOneLayoutAsync() {
    var versioned = LegacyCompositeChildIds.LegacyTypeName(typeof(string));

    var legacy = CompositeChildIdentity.LegacyForChild(_composite, 3, versioned);

    await Assert.That(legacy).IsEqualTo(_byHand(_composite, 3, versioned))
      .Because("the id is the composite's first 80 bits, the ordinal, and SHA-256 over the canonical string with the name as written");
    await Assert.That(legacy).IsNotEqualTo(CompositeChildIdentity.ForChild(_composite, 3, typeof(string)))
      .Because("since #2266 the version is left out of the hash, so a versioned name derived another id");
    await Assert.That(CompositeChildIdentity.LegacyForChild(_composite, 3, STORED)).IsEqualTo(CompositeChildIdentity.ForChild(_composite, 3, STORED))
      .Because("a name already written without the version derived the id it still derives");
  }

  [Test]
  public async Task LegacyTypeName_IsTheVersionedAssemblyQualifiedNameAsync() {
    var name = LegacyCompositeChildIds.LegacyTypeName(typeof(string));

    await Assert.That(name).StartsWith("System.String, System.Private.CoreLib, Version=");
  }

  [Test]
  public async Task LegacyTypeNames_ResolveAStoredNameThroughTheCatalogAsync() {
    var names = LegacyCompositeChildIds.LegacyTypeNames(new Catalog(typeof(string)));

    await Assert.That(names(STORED)).IsEqualTo(LegacyCompositeChildIds.LegacyTypeName(typeof(string)));
    await Assert.That(names("App.Contracts.Unknown, App.Contracts")).IsNull().Because("a type this service does not know has no rendering");
    await Assert.That(() => LegacyCompositeChildIds.LegacyTypeNames(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// A child id hashed the name its type had that day. Rendering a former name as today's type would recompute a
  /// different id, so it has no rendering, although reads do resolve it.
  /// </summary>
  [Test]
  public async Task LegacyTypeNames_AFormerName_HasNoRenderingAsync() {
    const string former = "Whizbang.Core.Messaging.RedeliveryComposite, Whizbang.Core";
    var type = typeof(Whizbang.Core.Minting.RedeliveryComposite);

    var read = EventTypeMatchingHelper.TryResolveType(EventTypeMatchingHelper.BuildTypeLookup([type]), former, out _);

    await Assert.That(read).IsTrue().Because("otherwise the name is unknown and this test proves nothing");
    await Assert.That(LegacyCompositeChildIds.LegacyTypeNames(new Catalog(type))(former)).IsNull();
  }

  /// <summary>
  /// #2868: the asker sends its own rendering of the types it asks about, version and all, so a child it derived under
  /// another build of the contract assembly is recomputed with the name it actually hashed.
  /// </summary>
  [Test]
  public async Task Renderings_AreTheOriginsOwnAndTheAskersForTheStoredName_EachOnceAsync() {
    var own = LegacyCompositeChildIds.LegacyTypeName(typeof(string));
    var askers = own.Replace("Version=", "Version=9.", StringComparison.Ordinal);

    var both = LegacyCompositeChildIds.Renderings(new Catalog(typeof(string)), [askers, own, "App.Contracts.Other, App.Contracts, Version=1.0.0.0"]);
    var askersOnly = LegacyCompositeChildIds.Renderings(catalog: null, [askers]);
    var ownOnly = LegacyCompositeChildIds.Renderings(new Catalog(typeof(string)), askerRenderings: null);

    await Assert.That(both(STORED)).IsEquivalentTo([own, askers]).Because("each distinct rendering of the stored name, once");
    await Assert.That(askersOnly(STORED)).IsEquivalentTo([askers]);
    await Assert.That(ownOnly(STORED)).IsEquivalentTo([own]);
    await Assert.That(ownOnly("App.Contracts.Unknown, App.Contracts")).IsEmpty();
  }

  [Test]
  public async Task Match_AnAskedIdDerivedUnderTheAskersBuild_NamesTheOriginsCopyAsync() {
    var askers = LegacyCompositeChildIds.LegacyTypeName(typeof(string)).Replace("Version=", "Version=9.", StringComparison.Ordinal);
    var copy = _candidate(_origin(2), STORED, 31);
    var asked = _byHand(_composite, 2, askers);

    var withTheAskers = LegacyCompositeChildIds.Match([asked], [copy], LegacyCompositeChildIds.Renderings(new Catalog(typeof(string)), [askers]));
    var withoutIt = LegacyCompositeChildIds.Match([asked], [copy], _names);

    await Assert.That(withTheAskers[asked]).IsEqualTo(copy);
    await Assert.That(withoutIt).IsEmpty().Because("the origin's own build renders another version, which hashes another id");
  }

  // ── matching an asked id to the origin's copy ─────────────────────────

  [Test]
  public async Task Match_AnAskedLegacyId_NamesTheOriginsCopyAtItsOrdinal_WhateverIdTheOriginGaveItAsync() {
    // The origin stored its children under ids of its own (an emission of the composite), sharing the prefix and ordinal.
    var first = _candidate(_origin(0), STORED, 11);
    var second = _candidate(_origin(1), STORED, 12);
    var asked = _legacy(1);

    var matches = LegacyCompositeChildIds.Match([asked, _legacy(5)], [first, second, second], _names);

    await Assert.That(matches.Count).IsEqualTo(1).Because("an ordinal the origin holds no copy at names nothing");
    await Assert.That(matches[asked]).IsEqualTo(second);
  }

  [Test]
  public async Task Match_ACandidateOfAnotherType_OrWithoutItsCompositeAsCause_NamesNothingAsync() {
    var otherType = _candidate(_origin(0), "System.Int32, System.Private.CoreLib", 11);
    var noCause = _candidate(_origin(1), STORED, 12) with { CausationId = null };
    var foreignCause = _candidate(_origin(2), STORED, 13) with { CausationId = Guid.Parse("01939a1b-ffff-7e4f-8a5b-6c7d8e9f0a1b") };
    var unknownName = _candidate(_origin(3), "App.Contracts.Unknown, App.Contracts", 14);

    var matches = LegacyCompositeChildIds.Match([_legacy(0), _legacy(1), _legacy(2), _legacy(3)],
      [otherType, noCause, foreignCause, unknownName], _names);

    await Assert.That(matches).IsEmpty()
      .Because("the recomputed id needs the asked type, the composite the copy was caused by, and the type's rendering");
  }

  [Test]
  public async Task Match_TwoCopiesThatRecomputeOneId_NameNeitherAsync() {
    var one = _candidate(_origin(2), STORED, 21);
    var other = _candidate(DerivedIdentity.FromCanonical(_composite, 2, "another derivation"), STORED, 22);

    var matches = LegacyCompositeChildIds.Match([_legacy(2)], [one, other], _names);

    await Assert.That(matches).IsEmpty().Because("an ambiguous answer is no answer");
  }

  [Test]
  public async Task Match_PastTheSaturatedOrdinalField_TheRankInCommitOrderIsTheOrdinalAsync() {
    // Ordinals from 4095 up share the saturated field; the copies were committed in the composite's order.
    var at4095 = _candidate(_origin(4095), STORED, 100);
    var at4096 = _candidate(_origin(4096), STORED, 101);
    var unstamped = _candidate(_origin(4097), STORED, null);

    var matches = LegacyCompositeChildIds.Match([_legacy(4096), _legacy(4097), _legacy(4095)], [unstamped, at4096, at4095], _names);

    await Assert.That(matches[_legacy(4095)]).IsEqualTo(at4095);
    await Assert.That(matches[_legacy(4096)]).IsEqualTo(at4096);
    await Assert.That(matches[_legacy(4097)]).IsEqualTo(unstamped).Because("a copy not yet stamped sorts after every stamped one");
  }

  [Test]
  public async Task Match_NullArguments_ThrowAsync() {
    await Assert.That(() => LegacyCompositeChildIds.Match(null!, [], _names)).Throws<ArgumentNullException>();
    await Assert.That(() => LegacyCompositeChildIds.Match([], null!, _names)).Throws<ArgumentNullException>();
    await Assert.That(() => LegacyCompositeChildIds.Match([], [], null!)).Throws<ArgumentNullException>();
  }

  // ── #2962: the shape real origins hold ────────────────────────────────

  /// <summary>
  /// #2962, characterizing the hash path this change keeps: on the shape real origins hold, the origin's copy of a child
  /// records the inbound command that made its receptor emit the composite as its first hop's cause, never the composite,
  /// and the receiver hashed a contract version no current build renders. The hash path matches nothing on it.
  /// </summary>
  [Test]
  public async Task Match_TheRealShape_TheHashPathPlacesNothingAsync() {
    var copy = _candidate(_origin(0), STORED, 31) with { CausationId = _command };
    var older = _olderBuild(0);

    var matches = LegacyCompositeChildIds.Match([older], [copy], _names);

    await Assert.That(matches).IsEmpty()
      .Because("the copy's cause is the command, not the composite, and no rendering the origin or asker holds now is 1.65");
  }

  // ── #2962: placing by correspondence ─────────────────────────────────

  /// <summary>
  /// #2962, the shape real origins hold, with a null inner event: the composite was [A, null, B, C], all of one type. The
  /// origin numbered its copies over the non-null children (0, 1, 2); the receiver numbered its children by their place in
  /// the composite (0, 2, 3) and hashed an older contract version. The two sets correspond exactly (same count, same types in
  /// ordinal order, the receiver's ordinal never behind the origin's and never falling back), so each child is placed at
  /// its own copy by rank: B at B, not at C.
  /// </summary>
  [Test]
  public async Task MatchByCorrespondence_TheNullGapShape_PlacesEachChildAtItsOwnCopy_ByRankAsync() {
    LegacyChildCandidate[] copies = [_copyAt(0, 11), _copyAt(1, 12), _copyAt(2, 13)];
    Guid[] held = [_olderBuild(0), _olderBuild(2), _olderBuild(3)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(held, [.. held.Select(h => _heldOf(h))], _read(copies));

    await Assert.That(matches.Count).IsEqualTo(3);
    await Assert.That(matches[held[0]]).IsEqualTo(copies[0]);
    await Assert.That(matches[held[1]]).IsEqualTo(copies[1]).Because("B is the receiver's second child and the origin's second copy");
    await Assert.That(matches[held[2]]).IsEqualTo(copies[2]);
  }

  [Test]
  public async Task MatchByCorrespondence_OnlyTheAskedUnknownIdsAreAnswered_AndAnUnheldTypeIsLeftOutOfTheComparisonAsync() {
    // The origin also wrote a child of a type this receiver does not keep, between its two kept children.
    LegacyChildCandidate[] copies = [_copyAt(0, 11), _copyAt(1, 12, INT), _copyAt(2, 13)];
    Guid[] held = [_olderBuild(0), _olderBuild(2)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence([held[1]], [.. held.Select(h => _heldOf(h))], _read(copies));

    await Assert.That(matches.Count).IsEqualTo(1).Because("only the asked unknown id is answered, though both correspond");
    await Assert.That(matches[held[1]]).IsEqualTo(copies[2]).Because("the other type's copy is not compared: the receiver keeps none of it");
  }

  [Test]
  public async Task MatchByCorrespondence_AnEventTheReceiverHoldsUnderTheOriginsOwnId_IsLeftOutOfBothSidesAsync() {
    // An event the origin emitted while handling a child keeps the prefix; the receiver holds it under the origin's id.
    var emitted = _candidate(DerivedIdentity.FromCanonical(_composite, 1, "emitted while handling child 0"), STORED, 20);
    LegacyChildCandidate[] copies = [_copyAt(0, 11), emitted, _copyAt(1, 12)];
    Guid[] held = [_olderBuild(0), _olderBuild(1)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(held, [.. held.Select(h => _heldOf(h)), _heldOf(emitted.EventId)],
      _read(copies));

    await Assert.That(matches[held[0]]).IsEqualTo(copies[0]);
    await Assert.That(matches[held[1]]).IsEqualTo(copies[2]).Because("an event both sides hold under one id is placed by that id, not by rank");
  }

  [Test]
  public async Task MatchByCorrespondence_AVersionedNameOnEitherSide_ComparesVersionFreeAsync() {
    var versioned = LegacyCompositeChildIds.LegacyTypeName(typeof(string));
    LegacyChildCandidate[] copies = [_copyAt(0, 11, versioned), _copyAt(1, 12)];
    Guid[] held = [_olderBuild(0), _olderBuild(1)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(held, [_heldOf(held[0]), new HeldEvent(held[1], versioned)], _read(copies));

    await Assert.That(matches.Count).IsEqualTo(2);
  }

  /// <summary>
  /// #3242: the receiver holds the origin's copy of the middle child under the origin's id, beside its own legacy copy of
  /// it, and legacy copies of the two other children, of three types. The legacy copy is the same child by structure (same
  /// prefix, ordinal field and version-free type) as the origin's copy it holds: a duplicate, set aside, so the rest
  /// corresponds and both siblings are placed. The duplicate itself is not placed: the origin holds no other copy of it.
  /// </summary>
  [Test]
  public async Task MatchByCorrespondence_ALegacyCopyBesideTheOriginsCopyOfTheSameChild_IsSetAside_AndItsSiblingsArePlacedAsync() {
    LegacyChildCandidate[] copies = [_copyAt(0, 11), _copyAt(1, 12, INT), _copyAt(2, 13, LONG)];
    Guid[] legacy = [_olderBuild(0), _olderBuild(1), _olderBuild(2)];
    HeldEvent[] held = [_heldOf(legacy[0]), _heldOf(legacy[1], INT), _heldOf(legacy[2], LONG), _heldOf(copies[1].EventId, INT)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(legacy, held, _read(copies));

    await Assert.That(matches.Count).IsEqualTo(2).Because("the duplicate is set aside and never placed");
    await Assert.That(matches[legacy[0]]).IsEqualTo(copies[0]);
    await Assert.That(matches[legacy[2]]).IsEqualTo(copies[2]);
  }

  /// <summary>#3242: the same with every child of one type, the shape the harness's earlier duplicate scenario holds.</summary>
  [Test]
  public async Task MatchByCorrespondence_ALegacyDuplicateAmongChildrenOfOneType_IsSetAside_AndItsSiblingsArePlacedAsync() {
    LegacyChildCandidate[] copies = [_copyAt(0, 11), _copyAt(1, 12), _copyAt(2, 13)];
    Guid[] legacy = [_olderBuild(0), _olderBuild(1), _olderBuild(2)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(legacy, [.. legacy.Select(h => _heldOf(h)), _heldOf(copies[1].EventId)],
      _read(copies));

    await Assert.That(matches.Count).IsEqualTo(2);
    await Assert.That(matches[legacy[0]]).IsEqualTo(copies[0]);
    await Assert.That(matches[legacy[2]]).IsEqualTo(copies[2]);
  }

  /// <summary>
  /// #3242, the null-gap guard: a composite of [null, B, C] of one type. The origin numbered its copies over the non-null
  /// children (B at 0, C at 1), the receiver by place (B at 1, C at 2), and the receiver holds the origin's copy of C, which
  /// sits at the ordinal of its legacy copy of B. Setting aside the legacy copy at that ordinal would pair B with C's copy
  /// and then place C at B's copy. The duplicate must take the rank of the copy it duplicates in the whole correspondence;
  /// here it does not, so the prefix stays unknown, as it is without the set-aside.
  /// </summary>
  [Test]
  public async Task MatchByCorrespondence_ASetAsideThatWouldShiftTheRanks_LeavesThePrefixUnknownAsync() {
    LegacyChildCandidate[] copies = [_copyAt(0, 11), _copyAt(1, 12)];
    Guid[] legacy = [_olderBuild(1), _olderBuild(2)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(legacy, [.. legacy.Select(h => _heldOf(h)), _heldOf(copies[1].EventId)],
      _read(copies));

    await Assert.That(matches).IsEmpty().Because("a misplaced event is worse than an unknown one");
  }

  /// <summary>#3242: with the duplicate set aside, the rest must still correspond exactly, or the prefix stays unknown.</summary>
  [Test]
  public async Task MatchByCorrespondence_ASetAsideWhoseRestDoesNotCorrespond_LeavesThePrefixUnknownAsync() {
    // The origin wrote a fourth child of a kept type the receiver lacks.
    LegacyChildCandidate[] copies = [_copyAt(0, 11), _copyAt(1, 12), _copyAt(2, 13), _copyAt(3, 14)];
    Guid[] legacy = [_olderBuild(0), _olderBuild(1), _olderBuild(2)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(legacy, [.. legacy.Select(h => _heldOf(h)), _heldOf(copies[1].EventId)],
      _read(copies));

    await Assert.That(matches).IsEmpty();
  }

  /// <summary>
  /// #3242: a held origin copy is no twin of a legacy copy of another type at its ordinal, nor of one at another ordinal;
  /// neither is set aside, so the counts differ and the prefix stays unknown.
  /// </summary>
  [Test]
  [Arguments("another type at the ordinal")]
  [Arguments("the type at another ordinal")]
  public async Task MatchByCorrespondence_AnOriginCopyOfAnotherChild_SetsNothingAsideAsync(string shape) {
    LegacyChildCandidate[] copies = shape == "another type at the ordinal"
      ? [_copyAt(0, 11), _copyAt(1, 12, INT), _copyAt(2, 13)]
      : [_copyAt(0, 11), _copyAt(1, 12), _copyAt(3, 13)];
    Guid[] legacy = [_olderBuild(0), _olderBuild(1), _olderBuild(2)];
    var heldCopy = shape == "another type at the ordinal" ? copies[1] : copies[2];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(legacy,
      [.. legacy.Select(h => _heldOf(h)), _heldOf(heldCopy.EventId, heldCopy.EventType)], _read(copies));

    await Assert.That(matches).IsEmpty().Because(shape);
  }

  /// <summary>
  /// #3242: two held origin copies at one ordinal of one type: neither is the legacy copy's twin, so nothing is set aside.
  /// </summary>
  [Test]
  public async Task MatchByCorrespondence_TwoHeldOriginCopiesAtOneOrdinal_AreNoTwin_AndSetNothingAsideAsync() {
    var again = _candidate(DerivedIdentity.FromCanonical(_composite, 1, "again"), STORED, 14);
    LegacyChildCandidate[] copies = [_copyAt(0, 11), _copyAt(1, 12), again, _copyAt(2, 13)];
    Guid[] legacy = [_olderBuild(0), _olderBuild(1), _olderBuild(2)];

    var matches = LegacyCompositeChildIds.MatchByCorrespondence(legacy,
      [.. legacy.Select(h => _heldOf(h)), _heldOf(copies[1].EventId), _heldOf(again.EventId)], _read(copies));

    await Assert.That(matches).IsEmpty();
  }

  /// <summary>#2962: every way the two sets can fail to correspond exactly leaves the whole prefix unknown.</summary>
  [Test]
  [Arguments("a child the receiver lacks: the counts differ")]
  [Arguments("a type mismatch at one rank")]
  [Arguments("two of the receiver's children at one ordinal")]
  [Arguments("two origin events of the type at one ordinal")]
  [Arguments("an event the origin emitted while handling a child, of a type the receiver keeps, which it does not hold")]
  [Arguments("an event at the same position as one of the children, of a type the receiver keeps")]
  [Arguments("ordinals past the 12-bit field, which cannot be ordered")]
  [Arguments("the receiver's ordinal behind the origin's")]
  [Arguments("the receiver's lead over the origin falling back")]
  [Arguments("the origin's read cut off at its bound")]
  public async Task MatchByCorrespondence_AnythingButAnExactCorrespondence_LeavesThePrefixUnknownAsync(string shape) {
    var (held, copies) = _inexact(shape);

    var matches = LegacyCompositeChildIds.MatchByCorrespondence([.. held.Select(h => h.EventId)], held, copies);

    await Assert.That(matches).IsEmpty().Because(shape);
  }

  [Test]
  public async Task MatchByCorrespondence_APrefixWithNoUnknownIdOrNoCopiesRead_NamesNothingAsync() {
    LegacyChildCandidate[] copies = [_copyAt(0, 11)];
    var held = _olderBuild(0);
    var otherPrefix = _byHand(Guid.Parse("01939a1b-2c3d-7e4f-8a5c-6c7d8e9f0a1b"), 0, OLDER);

    var notAsked = LegacyCompositeChildIds.MatchByCorrespondence([], [_heldOf(held)], _read(copies));
    var noCopies = LegacyCompositeChildIds.MatchByCorrespondence([otherPrefix], [_heldOf(otherPrefix)], _read(copies));

    await Assert.That(notAsked).IsEmpty();
    await Assert.That(noCopies).IsEmpty().Because("nothing was read under that prefix, so nothing corresponds");
  }

  [Test]
  public async Task MatchByCorrespondence_NullArguments_ThrowAsync() {
    await Assert.That(() => LegacyCompositeChildIds.MatchByCorrespondence(null!, [], [])).Throws<ArgumentNullException>();
    await Assert.That(() => LegacyCompositeChildIds.MatchByCorrespondence([], null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => LegacyCompositeChildIds.MatchByCorrespondence([], [], null!)).Throws<ArgumentNullException>();
  }

  // ── fixture ───────────────────────────────────────────────────────────

  private static IReadOnlyList<string> _names(string stored) =>
    stored switch {
      STORED => [LegacyCompositeChildIds.LegacyTypeName(typeof(string))],
      "System.Int32, System.Private.CoreLib" => [LegacyCompositeChildIds.LegacyTypeName(typeof(int))],
      _ => [],
    };

  // The id a receiver's typed expansion derived for the child at the ordinal before #2266.
  private static Guid _legacy(int ordinal) => _byHand(_composite, ordinal, LegacyCompositeChildIds.LegacyTypeName(typeof(string)));

  // The id a receiver derived before #2266 on an older build of the contract assembly than either side renders now.
  private static Guid _olderBuild(int ordinal) => _byHand(_composite, ordinal, OLDER);

  private const string INT = "System.Int32, System.Private.CoreLib";
  private const string LONG = "System.Int64, System.Private.CoreLib";
  private const string OLDER = "System.String, System.Private.CoreLib, Version=1.65.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e";

  // The origin's copy at its own ordinal, its first hop naming the command.
  private static LegacyChildCandidate _copyAt(int ordinal, long sequence, string type = STORED) =>
    _candidate(_origin(ordinal), type, sequence) with { CausationId = _command };

  private static HeldEvent _heldOf(Guid id, string type = STORED) => new(id, type);

  private static LegacyChildCopy[] _read(IEnumerable<LegacyChildCandidate> copies, bool truncated = false) =>
    [.. copies.Select(c => new LegacyChildCopy(c.EventId, c, truncated))];

  // The held set and the origin's read for each shape that does not correspond exactly.
  private static (HeldEvent[] Held, LegacyChildCopy[] Copies) _inexact(string shape) {
    HeldEvent[] three = [_heldOf(_olderBuild(0)), _heldOf(_olderBuild(1)), _heldOf(_olderBuild(2))];
    LegacyChildCandidate[] threeCopies = [_copyAt(0, 11), _copyAt(1, 12), _copyAt(2, 13)];
    return shape switch {
      "a child the receiver lacks: the counts differ" => ([three[0], three[2]], _read(threeCopies)),
      "a type mismatch at one rank" => ([three[0], three[1] with { EventType = INT }, three[2]], _read([_copyAt(0, 11), _copyAt(1, 12), _copyAt(2, 13, INT)])),
      "two of the receiver's children at one ordinal" => ([three[0], three[1], _heldOf(_byHand(_composite, 1, OLDER + " "))], _read(threeCopies)),
      "two origin events of the type at one ordinal" =>
        (three, _read([_copyAt(0, 11), _copyAt(1, 12), _candidate(DerivedIdentity.FromCanonical(_composite, 1, "again"), STORED, 14)])),
      "an event the origin emitted while handling a child, of a type the receiver keeps, which it does not hold" =>
        (three, _read([.. threeCopies, _candidate(DerivedIdentity.FromCanonical(_composite, 0, "emitted while handling child 0"), STORED, 15)])),
      "an event at the same position as one of the children, of a type the receiver keeps" =>
        (three, _read([.. threeCopies, _candidate(DerivedIdentity.AtTheSamePosition(_origin(2), "redelivered"), STORED, 16)])),
      "ordinals past the 12-bit field, which cannot be ordered" =>
        ([_heldOf(_olderBuild(4095)), _heldOf(_olderBuild(4096))], _read([_copyAt(4095, 11), _copyAt(4096, 12)])),
      "the receiver's ordinal behind the origin's" => ([three[0], three[1]], _read([_copyAt(0, 11), _copyAt(2, 13)])),
      "the receiver's lead over the origin falling back" =>
        ([three[0], _heldOf(_olderBuild(3)), _heldOf(_olderBuild(4))], _read([_copyAt(0, 11), _copyAt(1, 12), _copyAt(3, 13)])),
      "the origin's read cut off at its bound" => (three, _read(threeCopies, truncated: true)),
      _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };
  }

  // An id the origin gave its own copy: the composite's prefix and the ordinal, with hash bits of another derivation.
  private static Guid _origin(int ordinal) => DerivedIdentity.FromCanonical(_composite, ordinal, $"emission {ordinal}");

  private static LegacyChildCandidate _candidate(Guid id, string type, long? sequence) =>
    new(id, _composite, type, sequence is null ? "unstamped" : "positioned", sequence, "tenant-a", Guid.Parse("01939a1b-0000-7000-8000-000000000001"));

  // The pre-#2266 layout, written out independently of the library.
  private static Guid _byHand(Guid composite, int ordinal, string typeName) {
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"whizbang.composite-child.v2\n{composite:N}\n{ordinal}\n{typeName}"));
    var id = new byte[16];
    composite.TryWriteBytes(id, bigEndian: true, out _);
    id[6] = (byte)(0x70 | (id[6] & 0x0F));
    id[8] = (byte)(0x80 | (id[8] & 0x3F));
    var field = Math.Min(ordinal, 0xFFF);
    id[10] = (byte)(field >> 4);
    id[11] = (byte)(((field & 0x0F) << 4) | (hash[0] & 0x0F));
    Array.Copy(hash, 1, id, 12, 4);
    return new Guid(id, bigEndian: true);
  }

  private sealed class Catalog(params Type[] types) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() =>
      [.. types.Select(t => new MessageTypeCatalogEntry(t, t.FullName!, "event", null))];
  }
}
