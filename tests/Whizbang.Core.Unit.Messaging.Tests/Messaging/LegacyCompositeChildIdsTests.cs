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

  /// <summary>
  /// #2962: the origin places the asked id at the one event it wrote under the same composite prefix and ordinal whose
  /// version-free type is the one the asker stores the event under. No hash, so neither the copy's first hop nor the
  /// contract version the receiver hashed matters.
  /// </summary>
  [Test]
  public async Task MatchByOrdinalAndType_TheRealShape_NamesTheOneCopyAtThePrefixOrdinalAndTypeAsync() {
    var copy = _candidate(_origin(0), STORED, 31) with { CausationId = _command };
    var sibling = _candidate(_origin(1), STORED, 32) with { CausationId = _command };
    var asked = _olderBuild(0);

    var matches = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(asked, copy), _copy(asked, sibling)],
      new Dictionary<Guid, string> { [asked] = STORED });

    await Assert.That(matches.Count).IsEqualTo(1);
    await Assert.That(matches[asked]).IsEqualTo(copy)
      .Because("the copy shares the asked id's composite prefix, ordinal and version-free type; its sibling sits at another ordinal");
  }

  /// <summary>
  /// #2962: under one composite prefix and ordinal the origin can hold more than the child (an event derived from one of
  /// the composite's children keeps its first 80 bits; a second derivation of the same child; ordinals past the 12-bit
  /// field). Two of the asked type name neither: an ambiguous answer is no answer.
  /// </summary>
  [Test]
  public async Task MatchByOrdinalAndType_TwoCopiesOfTheAskedType_NameNeitherAsync() {
    var one = _candidate(_origin(2), STORED, 21);
    var other = _candidate(DerivedIdentity.FromCanonical(_composite, 2, "an event emitted while handling a child"), STORED, 22);
    var asked = _olderBuild(2);

    var matches = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(asked, one), _copy(asked, other)],
      new Dictionary<Guid, string> { [asked] = STORED });

    await Assert.That(matches).IsEmpty().Because("two events of the asked type share the prefix and ordinal");
  }

  [Test]
  public async Task MatchByOrdinalAndType_ACopyOfAnotherType_NamesNothing_AndTheAskedTypeDisambiguatesAsync() {
    var otherType = _candidate(_origin(3), "System.Int32, System.Private.CoreLib", 21);
    var asked = _olderBuild(3);
    var copy = _candidate(DerivedIdentity.FromCanonical(_composite, 3, "the child"), STORED, 22);

    var alone = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(asked, otherType)], new Dictionary<Guid, string> { [asked] = STORED });
    var beside = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(asked, otherType), _copy(asked, copy)],
      new Dictionary<Guid, string> { [asked] = STORED });

    await Assert.That(alone).IsEmpty().Because("an event of another type at the ordinal is not the asked child");
    await Assert.That(beside[asked]).IsEqualTo(copy).Because("the type picks the child out among the events at the ordinal");
  }

  [Test]
  public async Task MatchByOrdinalAndType_AVersionedRenderingOnEitherSide_ComparesVersionFreeAsync() {
    var versioned = LegacyCompositeChildIds.LegacyTypeName(typeof(string));
    var storedVersioned = _candidate(_origin(4), versioned, 41);
    var askedA = _olderBuild(4);
    var askedB = _olderBuild(5);
    var plain = _candidate(_origin(5), STORED, 42);

    var matches = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(askedA, storedVersioned), _copy(askedB, plain)],
      new Dictionary<Guid, string> { [askedA] = STORED, [askedB] = versioned });

    await Assert.That(matches[askedA]).IsEqualTo(storedVersioned);
    await Assert.That(matches[askedB]).IsEqualTo(plain);
  }

  [Test]
  public async Task MatchByOrdinalAndType_ATruncatedRead_AnUnaskedType_OrAnotherPrefixOrOrdinal_NamesNothingAsync() {
    var asked = _olderBuild(6);
    var copy = _candidate(_origin(6), STORED, 61);
    var noType = _olderBuild(7);
    var otherOrdinal = _olderBuild(8);
    var otherPrefix = _olderBuild(9);
    var foreign = _candidate(DerivedIdentity.FromCanonical(Guid.Parse("01939a1b-2c3d-7e4f-8a5c-6c7d8e9f0a1b"), 9, "x"), STORED, 91);
    var types = new Dictionary<Guid, string> { [asked] = STORED, [otherOrdinal] = STORED, [otherPrefix] = STORED };

    var truncated = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(asked, copy) with { Truncated = true }], types);
    var untyped = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(noType, _candidate(_origin(7), STORED, 71))], types);
    var mismatched = LegacyCompositeChildIds.MatchByOrdinalAndType(
      [_copy(otherOrdinal, _candidate(_origin(1), STORED, 81)), _copy(otherPrefix, foreign)], types);

    await Assert.That(truncated).IsEmpty().Because("a read that stopped at its bound cannot rule out a second event of the type");
    await Assert.That(untyped).IsEmpty().Because("an asker that sent no type for the id gives nothing to compare");
    await Assert.That(mismatched).IsEmpty().Because("only an event under the asked id's own prefix and ordinal can be its child");
  }

  [Test]
  public async Task MatchByOrdinalAndType_OneEventReadTwice_IsOneCopyAsync() {
    var asked = _olderBuild(10);
    var copy = _candidate(_origin(10), STORED, 101);
    var archived = copy with { State = "archived" };

    var matches = LegacyCompositeChildIds.MatchByOrdinalAndType([_copy(asked, copy), _copy(asked, archived)],
      new Dictionary<Guid, string> { [asked] = STORED });

    await Assert.That(matches[asked]).IsEqualTo(copy).Because("the store and the archive table naming one event is still one event");
  }

  [Test]
  public async Task AskedTypesById_MapsEachAskedIdToItsGroupsType_FirstGroupWinningAsync() {
    var a = _olderBuild(11);
    var b = _olderBuild(12);

    var byId = LegacyCompositeChildIds.AskedTypesById(
      [new(STORED, [a, b]), new("System.Int32, System.Private.CoreLib", [b]), new("App.Contracts.Empty, App.Contracts", null!)]);
    var none = LegacyCompositeChildIds.AskedTypesById(null);

    await Assert.That(byId[a]).IsEqualTo(STORED);
    await Assert.That(byId[b]).IsEqualTo(STORED).Because("an id named under two types keeps the first, as the asker never sends");
    await Assert.That(byId.Count).IsEqualTo(2).Because("a group read without ids names none");
    await Assert.That(none).IsEmpty().Because("an asker that predates the field sends none");
  }

  [Test]
  public async Task MatchByOrdinalAndType_NullArguments_ThrowAsync() {
    await Assert.That(() => LegacyCompositeChildIds.MatchByOrdinalAndType(null!, new Dictionary<Guid, string>())).Throws<ArgumentNullException>();
    await Assert.That(() => LegacyCompositeChildIds.MatchByOrdinalAndType([], null!)).Throws<ArgumentNullException>();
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
  private static Guid _olderBuild(int ordinal) =>
    _byHand(_composite, ordinal, "System.String, System.Private.CoreLib, Version=1.65.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e");

  private static LegacyChildCopy _copy(Guid asked, LegacyChildCandidate candidate) => new(asked, candidate, Truncated: false);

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
