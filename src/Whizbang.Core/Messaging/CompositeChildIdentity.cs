// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Minting;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Derives the identity of a composite's child from the composite's own id, the child's ordinal within
/// the composite, and the child's type, so that expanding the same composite twice produces the same
/// child rows and the inbox primary key absorbs the repeat instead of storing a second copy.
/// </summary>
/// <remarks>
/// <para>
/// A composite is expanded again whenever its first expansion has not yet committed when the row is
/// re-offered: the claim loop re-emits every leased unprocessed row on every poll, and a second instance
/// takes the row once its lease lapses. With fresh child ids every expansion is a full set of new rows;
/// measured on a bulk import, one composite landed fifteen copies of each inner event. With ids derived
/// from the composite the repeat is a no-op at the primary key.
/// </para>
/// <para>
/// Same layout as <see cref="EmissionIdentity"/> (see <see cref="DerivedIdentity"/>): the composite id's first 80
/// bits, then the child's ordinal, then SHA-256 over <c>whizbang.composite-child.v2\n{composite}\n{ordinal}\n{type}</c> (the type version-free),
/// so one composite's children sort by their ordinals among themselves; an id orders nothing beyond that (#2801).
/// The ordinal is the child's position in the composite as the producer packed it, never its position in
/// the set a given consumer keeps, so two consumers of one composite derive the same id for the same child.
/// A composite that carries its children's original ids (<see cref="Whizbang.Core.Minting.IIdentityPreservingComposite"/>)
/// keeps them; derivation applies only where a fresh id would otherwise be minted.
/// </para>
/// <para>
/// <b>One rendering of the type (#2266).</b> Every path derives through <see cref="ForChild(Guid, int, Type)"/> or
/// <see cref="ForChild(Guid, int, string)"/>, and the type name enters the hash version-free
/// (<see cref="EventTypeMatchingHelper.NormalizeTypeName"/>: <c>Namespace.Type, Assembly</c>, generic arguments
/// likewise). The raw expansion reads the type off the wire, which is the publisher's versioned assembly-qualified
/// name; the typed expansion and the publisher's local fan-out have only the local CLR type. A receiver whose contract
/// assembly carries another version rendered another name from its own type and derived a third id for the same child,
/// so its stream digests disagreed with nothing missing. The version is the one part of the name no path can reproduce
/// from what another holds, so it is the part left out. A name the publisher already wrote without it (the framework's
/// stored form) derives the id it always did.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/composite-events#deterministic-child-ids</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityTests.cs</tests>
public static class CompositeChildIdentity {
  private const string PREFIX = "whizbang.composite-child.v2";

  /// <summary>The ordinal field's saturated value: an id at an ordinal of 4095 or more carries it (<see cref="DerivedIdentity"/>).</summary>
  private const int SATURATED_ORDINAL = 0xFFF;

  /// <summary>
  /// The child id for the <paramref name="ordinal"/>th inner event of <paramref name="compositeMessageId"/>, from the
  /// child's CLR type: the typed expansion and the publisher's local fan-out (#2266).
  /// </summary>
  /// <param name="compositeMessageId">The composite row's message id. Must not be empty.</param>
  /// <param name="ordinal">Zero-based position of the child within the composite.</param>
  /// <param name="childType">The child's runtime type.</param>
  /// <returns>The id every path derives for this child.</returns>
  /// <exception cref="ArgumentNullException">The type is null.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityCanonicalTests.cs:ForChild_TheTypeAndEveryRenderingOfItsName_DeriveOneIdAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityCanonicalTests.cs:ForChild_ANullType_ThrowsAsync</tests>
  public static Guid ForChild(Guid compositeMessageId, int ordinal, Type childType) =>
    _derive(compositeMessageId, ordinal, HashedTypeName(childType));

  /// <summary>
  /// The child id for the <paramref name="ordinal"/>th inner event of <paramref name="compositeMessageId"/>, from the
  /// child's type name as a bundle carries it on the wire: the raw expansion (#2266).
  /// </summary>
  /// <param name="compositeMessageId">The composite row's message id. Must not be empty.</param>
  /// <param name="ordinal">Zero-based position of the child within the composite.</param>
  /// <param name="wireTypeName">The child's type name, with or without the assembly version decoration.</param>
  /// <returns>The id every path derives for this child.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityCanonicalTests.cs:TryExpand_TheTypedAndTheRawPath_DeriveTheSameIds_WhenThePublisherRanAnotherBuildAsync</tests>
  public static Guid ForChild(Guid compositeMessageId, int ordinal, string wireTypeName) =>
    _derive(compositeMessageId, ordinal, wireTypeName);

  /// <summary>
  /// The type name a child id hashes (#2266): the canonical wire form, <see cref="TypeNameFormatter.Format"/>
  /// (<c>Namespace.Type, Assembly</c>, nested types with <c>+</c>, version-free at every depth). A name read off the wire
  /// goes through the one string normalizer, <see cref="EventTypeMatchingHelper.NormalizeTypeName"/>, which turns any
  /// rendering of a type's name into that same form (#2267), so a receiver on another build of any assembly in the name
  /// derives the same id.
  /// </summary>
  /// <param name="childType">The child's runtime type.</param>
  /// <returns>The name the child id is derived from.</returns>
  /// <exception cref="ArgumentNullException">The type is null.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityCanonicalTests.cs:HashedTypeName_IsOneDefinition_ForTheTypeAndForEveryRenderingOfItsNameAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityCanonicalTests.cs:HashedTypeName_ForATypeWithoutTypeArguments_IsTheCanonicalWireFormAsync</tests>
  internal static string HashedTypeName(Type childType) {
    ArgumentNullException.ThrowIfNull(childType);
    return TypeNameFormatter.Format(childType);
  }

  /// <summary>The one definition of the hashed name (see <see cref="HashedTypeName(Type)"/>), from a rendered name.</summary>
  /// <param name="typeName">The type name, with or without version decorations at any depth.</param>
  /// <returns>The name the child id is derived from.</returns>
  internal static string HashedTypeName(string typeName) => EventTypeMatchingHelper.NormalizeTypeName(typeName);

  /// <summary>
  /// Derives the child id for the <paramref name="ordinal"/>th inner event of <paramref name="compositeMessageId"/>. The
  /// type name enters the hash version-free, so any rendering of one type derives one id (#2266). Library code calls
  /// <see cref="ForChild(Guid, int, Type)"/> or <see cref="ForChild(Guid, int, string)"/>: this member is banned for it
  /// (BannedSymbols.txt, #2267), so a second call site does not compile.
  /// </summary>
  /// <param name="compositeMessageId">The composite row's message id. Must not be empty.</param>
  /// <param name="ordinal">Zero-based position of the child within the composite.</param>
  /// <param name="childTypeName">The child's type name, with or without the assembly version decoration.</param>
  /// <returns>A UUIDv7-shaped id that is identical for identical inputs.</returns>
  /// <exception cref="ArgumentException">The composite id is empty.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The ordinal is negative.</exception>
  /// <exception cref="ArgumentNullException">The type name is null.</exception>
  public static Guid Derive(Guid compositeMessageId, int ordinal, string childTypeName) =>
    _derive(compositeMessageId, ordinal, childTypeName);

  /// <summary>The id <see cref="ForChild(Guid, int, Type)"/> derives, and the fingerprint of its inputs (#2832).</summary>
  internal static Guid ForChild(Guid compositeMessageId, int ordinal, Type childType, out int fingerprint) =>
    _derive(compositeMessageId, ordinal, HashedTypeName(childType), out fingerprint);

  /// <summary>The id <see cref="ForChild(Guid, int, string)"/> derives, and the fingerprint of its inputs (#2832).</summary>
  internal static Guid ForChild(Guid compositeMessageId, int ordinal, string wireTypeName, out int fingerprint) =>
    _derive(compositeMessageId, ordinal, wireTypeName, out fingerprint);

  /// <summary>
  /// #3216: the id each child of <paramref name="composite"/> is stored under, by ordinal, as the publishing service's own
  /// fan-out and every receiver derive it: <see cref="ForChild(Guid, int, Type)"/> of the composite's id, the child's place
  /// in the composite (a null inner keeps its place) and its type. Null at a null inner's place.
  /// </summary>
  /// <param name="composite">An ordinary composite (one that carries no ids of its own).</param>
  /// <param name="compositeMessageId">The composite's message id.</param>
  /// <returns>One id per inner event, in the composite's order.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.CompositeChildPositions.cs:AnOrdinaryComposite_GoesOutWithEachStoredChildsPosition_ByOrdinalAsync</tests>
  internal static List<Guid?> IdsOf(ICompositeEvent composite, Guid compositeMessageId) {
    var ids = new List<Guid?>();
    var ordinal = 0;
    foreach (var inner in composite.InnerEvents) {
      ids.Add(inner is null ? null : ForChild(compositeMessageId, ordinal, inner.GetType()));
      ordinal++;
    }
    return ids;
  }

  /// <summary>
  /// Whether <paramref name="childId"/> is the id <see cref="ForChild(Guid, int, Type)"/> derives for a child of
  /// <paramref name="compositeMessageId"/> of type <paramref name="childType"/> (#3216). The ordinal is read back from the
  /// id's own ordinal field and the hash recomputed. Past ordinal 4094 the field saturates at 4095 and no longer carries
  /// the true ordinal, so the hash cannot be recomputed; such an id is recognized by what it does carry, the composite's
  /// first 80 bits and the saturated field, whatever its type. The SQL twin, <c>_wh_composite_child_of</c> (migrations 1490
  /// and 1511), answers the same, so a replay and the received-stream order recognize the same children.
  /// </summary>
  /// <remarks>
  /// A child derived before #2266 is not recognized: its hash covered the type name as its deriving build rendered it, the
  /// assembly version included, which no store keeps, and without the hash it carries nothing an ordinary emission of a
  /// handling of the same cause does not. It keeps its own id's place until the origin position fill places it (#2962).
  /// </remarks>
  /// <param name="childId">The stored event's id.</param>
  /// <param name="compositeMessageId">The message its first hop names as its cause.</param>
  /// <param name="childType">The event's type.</param>
  /// <returns>True when the id is that derivation; false for any other id, an empty composite id or a null type.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityTests.cs:IsDerivedChild_TheIdForChildDerives_IsRecognized_AndNothingElseAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityTests.cs:IsDerivedChild_PastTheSaturatedOrdinal_IsRecognizedByItsCompositesPrefixAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityTests.cs:IsDerivedChild_AChildDerivedBefore2266_IsNotRecognized_AndNothingStoredCanTellItFromAnEmissionAsync</tests>
  internal static bool IsDerivedChild(Guid childId, Guid compositeMessageId, Type? childType) {
    if (compositeMessageId == Guid.Empty || childType is null) {
      return false;
    }
    Span<byte> bytes = stackalloc byte[16];
    childId.TryWriteBytes(bytes, bigEndian: true, out _);
    var ordinal = (bytes[10] << 4) | (bytes[11] >> 4);
    if (ordinal == SATURATED_ORDINAL) {
      // The first 80 bits of every id derived from the composite, the version and variant forced as the derivation forces them.
      Span<byte> composite = stackalloc byte[16];
      compositeMessageId.TryWriteBytes(composite, bigEndian: true, out _);
      composite[6] = (byte)(0x70 | (composite[6] & 0x0F));
      composite[8] = (byte)(0x80 | (composite[8] & 0x3F));
      return bytes[..10].SequenceEqual(composite[..10]);
    }
    return _derive(compositeMessageId, ordinal, HashedTypeName(childType)) == childId;
  }

  /// <summary>
  /// #3216: the id a composite's child without an origin position is placed by: its composite's id raised to the top of the
  /// composite's own ordinal (its first 92 bits, the prefix and the ordinal field, then every hash bit set). Every event
  /// that shares the composite's prefix and ordinal sorts at or below it, so a child is placed after them (the creating
  /// event a nested composite shares them with: a receptor of that event emitted the composite), and before the next
  /// ordinal. Its own id, which carries its ordinal, breaks the tie among its siblings. The SQL twin is
  /// <c>_wh_composite_place</c> (migration 1511).
  /// </summary>
  /// <param name="compositeMessageId">The composite's id.</param>
  /// <returns>The id its children are placed by.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityTests.cs:PlaceOf_IsTheCompositesPrefixAndOrdinal_WithEveryHashBitSetAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CompositeChildOfSqlTests.cs:CompositePlace_IsTheCompositesIdAtTheTopOfItsOrdinal_AsInCSharpAsync</tests>
  internal static Guid PlaceOf(Guid compositeMessageId) {
    // A sort key, never an id: it is compared with ids and never stored or sent, so it mints no message identity. It keeps
    // the composite's version 7 prefix.
    Span<byte> key = stackalloc byte[16];
    compositeMessageId.TryWriteBytes(key, bigEndian: true, out _);
    key[11] |= 0x0F;
    key[12..].Fill(0xFF);
    return new Guid(key, bigEndian: true);
  }

  /// <summary>
  /// The id a composite's child was derived under before #2266 (#2868): the same layout and hash, over the type name exactly
  /// as the deriving path rendered it, with no normalization. A receiver's typed expansion hashed its own assembly-qualified
  /// name (<see cref="LegacyCompositeChildIds.LegacyTypeName"/>), version included, so an origin that recomputes it can
  /// place a child the receiver holds under that id.
  /// </summary>
  /// <param name="compositeMessageId">The composite's message id.</param>
  /// <param name="ordinal">The child's position in the composite.</param>
  /// <param name="legacyTypeName">The type name as the pre-#2266 path rendered it.</param>
  /// <returns>The pre-#2266 child id.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:LegacyForChild_HashesTheNameAsWritten_InTheOneLayoutAsync</tests>
  internal static Guid LegacyForChild(Guid compositeMessageId, int ordinal, string legacyTypeName) {
    var canonical = string.Concat(
      PREFIX, "\n",
      compositeMessageId.ToString("N"), "\n",
      ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture), "\n",
      legacyTypeName);
    return DerivedIdentity.FromCanonical(compositeMessageId, ordinal, canonical);
  }

  private static Guid _derive(Guid compositeMessageId, int ordinal, string childTypeName) =>
    _derive(compositeMessageId, ordinal, childTypeName, out _);

  private static Guid _derive(Guid compositeMessageId, int ordinal, string childTypeName, out int fingerprint) {
    if (compositeMessageId == Guid.Empty) {
      throw new ArgumentException("A deterministic child id needs the composite it was expanded from.", nameof(compositeMessageId));
    }
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    ArgumentNullException.ThrowIfNull(childTypeName);

    var canonical = string.Concat(
      PREFIX, "\n",
      compositeMessageId.ToString("N"), "\n",
      ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture), "\n",
      HashedTypeName(childTypeName));

    return DerivedIdentity.FromCanonical(compositeMessageId, ordinal, canonical, out fingerprint);
  }
}
