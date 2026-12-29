// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;

namespace Whizbang.Core.Messaging;

/// <summary>One event an origin wrote under a composite an asked id was derived from (#2868).</summary>
/// <param name="EventId">The origin's own id for the event.</param>
/// <param name="CausationId">The message its first hop records as its cause: for a composite's child, the composite.</param>
/// <param name="EventType">Its stored type name.</param>
/// <param name="State">The answer its position takes: <c>positioned</c>, <c>unstamped</c> or <c>archived</c>.</param>
/// <param name="CommitSequence">Its commit sequence, when it has one.</param>
/// <param name="TenantScope">The tenant scope it is stored under.</param>
/// <param name="StreamId">Its stream.</param>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
internal sealed record LegacyChildCandidate(Guid EventId, Guid? CausationId, string EventType, string State, long? CommitSequence,
  string? TenantScope, Guid StreamId);

/// <summary>
/// One event an origin wrote before the legacy boundary under a composite prefix an asker holds children under (#2962), as
/// <c>wh_legacy_child_copies</c> returns it.
/// </summary>
/// <param name="PrefixOf">An id under the prefix that was read (the prefix is its first 80 bits).</param>
/// <param name="Candidate">The event.</param>
/// <param name="Truncated">True when the read under the prefix stopped at its bound, so more events may lie under it.</param>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
internal sealed record LegacyChildCopy(Guid PrefixOf, LegacyChildCandidate Candidate, bool Truncated);

/// <summary>
/// Places a composite child a receiver holds under the id it derived before #2266 (#2868). Before #2266 a child id hashed
/// the child's type name exactly as the deriving path rendered it (<see cref="CompositeChildIdentity.LegacyForChild"/>); a
/// receiver's typed expansion hashed its assembly-qualified name, version included, while the origin stored the child under
/// another id. Both ids keep the composite's first 80 bits and the child's ordinal, so the origin finds its own copy among
/// the events it wrote in that range, recomputes each one's pre-#2266 id from the composite its first hop names, its
/// ordinal and the old type-name form, and answers the asked id with the copy whose recomputed id it is.
/// </summary>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs</tests>
internal static class LegacyCompositeChildIds {
  private const int SATURATED_ORDINAL = 0xFFF;

  /// <summary>
  /// The type name a pre-#2266 typed expansion hashed for <paramref name="type"/>: its assembly-qualified name, version,
  /// culture and key included, as <c>TypeNameFormatter.AssemblyQualifiedNameOrDisplay</c> renders it.
  /// </summary>
  /// <param name="type">The child's type.</param>
  /// <returns>The legacy rendering.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:LegacyTypeName_IsTheVersionedAssemblyQualifiedNameAsync</tests>
  internal static string LegacyTypeName(Type type) {
    // RS0030: the versioned name is banned as a key (#2267). It is exactly the rendering a child id hashed before #2266,
    // which is the one thing this reproduces, never a key of its own.
#pragma warning disable RS0030
    return TypeNameFormatter.AssemblyQualifiedNameOrDisplay(type);
#pragma warning restore RS0030
  }

  /// <summary>
  /// For a stored type name, the legacy rendering of the type this service knows by it (<see cref="LegacyTypeName"/>), or
  /// null when the catalog holds no such type.
  /// </summary>
  /// <param name="catalog">This service's message type catalog.</param>
  /// <returns>The lookup.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:LegacyTypeNames_ResolveAStoredNameThroughTheCatalogAsync</tests>
  internal static Func<string, string?> LegacyTypeNames(IMessageTypeCatalog catalog) {
    ArgumentNullException.ThrowIfNull(catalog);
    var lookup = EventTypeMatchingHelper.BuildTypeLookup([.. catalog.GetAll().Select(e => e.Type)]);
    // The id hashed the name of its day, so a former name has no rendering here: today's name would be a wrong one.
    return stored => EventTypeMatchingHelper.TryResolveCurrentName(lookup, stored, out var type) ? LegacyTypeName(type) : null;
  }

  /// <summary>
  /// For a stored type name, every rendering a pre-#2266 child id may have hashed (#2868): this service's own
  /// (<see cref="LegacyTypeNames"/>, when it has a catalog) and each the asker sent of that type (its own build's, which
  /// may carry another version of the contract assembly), each once.
  /// </summary>
  /// <param name="catalog">This service's message types, or null.</param>
  /// <param name="askerRenderings">The asker's renderings of the types it asked about, or null.</param>
  /// <returns>The lookup; an empty list for a type neither renders.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:Renderings_AreTheOriginsOwnAndTheAskersForTheStoredName_EachOnceAsync</tests>
  internal static Func<string, IReadOnlyList<string>> Renderings(IMessageTypeCatalog? catalog, IReadOnlyList<string>? askerRenderings) {
    var own = catalog is null ? null : LegacyTypeNames(catalog);
    var askers = (askerRenderings ?? []).ToLookup(EventTypeMatchingHelper.NormalizeTypeName, StringComparer.Ordinal);
    return stored => [.. new[] { own?.Invoke(stored) }.OfType<string>().Concat(askers[stored]).Distinct(StringComparer.Ordinal)];
  }

  /// <summary>
  /// The candidate each asked id names by its pre-#2266 derivation. A candidate counts only when its first hop's cause is
  /// a composite whose first 80 bits it shares; its ordinal is the one its own id carries, or past the 12-bit field's
  /// saturation its rank among the composite's saturated children in commit order. Two candidates that recompute one id
  /// name neither.
  /// </summary>
  /// <param name="asked">The ids asked about.</param>
  /// <param name="candidates">The events the origin wrote under the asked ids' composites.</param>
  /// <param name="legacyTypeName">The legacy renderings of a stored type name (<see cref="Renderings"/>).</param>
  /// <returns>Per asked id that matched, the candidate it names.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs</tests>
  internal static Dictionary<Guid, LegacyChildCandidate> Match(
      IEnumerable<Guid> asked, IEnumerable<LegacyChildCandidate> candidates, Func<string, IReadOnlyList<string>> legacyTypeName) {
    ArgumentNullException.ThrowIfNull(asked);
    ArgumentNullException.ThrowIfNull(candidates);
    ArgumentNullException.ThrowIfNull(legacyTypeName);
    var byLegacyId = _byLegacyId(candidates, legacyTypeName);
    var matches = new Dictionary<Guid, LegacyChildCandidate>();
    foreach (var id in asked) {
      if (byLegacyId.TryGetValue(id, out var match) && match is not null) {
        matches[id] = match;
      }
    }
    return matches;
  }

  /// <summary>
  /// Places the composite children a receiver holds under the ids it derived before #2266 by their exact correspondence with
  /// the origin's own copies under the composite's prefix (#2962), with no hash: whatever cause the copies' first hops name,
  /// whatever rendering of the type the receiver hashed, and however each side numbered the children.
  /// <para>
  /// Per prefix, events both sides hold under one id are left out (they are placed by that id), and the origin's events of
  /// types the receiver holds none of are left out (a consumer keeps only the types it consumes). What remains must
  /// correspond exactly: the same count; in ordinal order, the same version-free type at every rank; no two events of
  /// either side at one ordinal field (two copies of one child, or ordinals past the 12-bit field, which cannot be ordered);
  /// and the receiver's ordinal at or past the origin's at every rank, by a lead that never falls back. That last is the
  /// one way the two numberings can differ: an origin that numbered its copies over the composite's non-null children,
  /// against a receiver that numbered them by place in the composite, nulls included. The receiver's k-th child is then
  /// the origin's k-th copy. Anything else (an event one side lacks, a type out of place, a read cut off at its bound)
  /// leaves the whole prefix unknown: a misplaced event is worse than an unknown one.
  /// </para>
  /// <para>
  /// #3242: when that fails, a legacy child the receiver holds beside the origin's copy of the same child
  /// (<see cref="SameChild"/>), which the receiver also holds under the origin's id, is a duplicate, whatever its body. It
  /// is set aside and never placed: the origin's copy it duplicates joins the comparison, so the rest corresponds exactly
  /// or not at all, and the duplicate must take the rank of the copy it duplicates. That keeps a null gap from pairing a
  /// child with the copy of another child of its type at the same ordinal. It is tried only after the exact correspondence
  /// fails, because an event the origin emitted while handling a child keeps the composite's prefix too and may share a
  /// child's ordinal and type; held, it is left out of both sides as before.
  /// </para>
  /// </summary>
  /// <param name="unknown">The asked ids the origin does not hold: only these are answered.</param>
  /// <param name="held">Everything the receiver holds from the origin under the prefixes it sent (<see cref="RequestOriginPositions.HeldUnderAskedPrefixes"/>).</param>
  /// <param name="copies">The events the origin wrote under those prefixes (<c>wh_legacy_child_copies</c>).</param>
  /// <returns>Per unknown asked id that corresponds, the origin's copy of it.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByCorrespondence_TheNullGapShape_PlacesEachChildAtItsOwnCopy_ByRankAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByCorrespondence_AnythingButAnExactCorrespondence_LeavesThePrefixUnknownAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByCorrespondence_ALegacyCopyBesideTheOriginsCopyOfTheSameChild_IsSetAside_AndItsSiblingsArePlacedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByCorrespondence_ASetAsideThatWouldShiftTheRanks_LeavesThePrefixUnknownAsync</tests>
  internal static Dictionary<Guid, LegacyChildCandidate> MatchByCorrespondence(
      IReadOnlyCollection<Guid> unknown, IReadOnlyList<HeldEvent> held, IEnumerable<LegacyChildCopy> copies) {
    ArgumentNullException.ThrowIfNull(unknown);
    ArgumentNullException.ThrowIfNull(held);
    ArgumentNullException.ThrowIfNull(copies);
    var asked = unknown.ToHashSet();
    var read = copies.GroupBy(c => _prefix(c.PrefixOf)).ToDictionary(g => g.Key, g => g.ToList());
    var matches = new Dictionary<Guid, LegacyChildCandidate>();
    foreach (var prefix in held.GroupBy(h => _prefix(h.EventId))) {
      if (!prefix.Any(h => asked.Contains(h.EventId)) || !read.TryGetValue(prefix.Key, out var origin) || origin.Exists(c => c.Truncated)) {
        continue;
      }
      var heldIds = prefix.Select(h => h.EventId).ToHashSet();
      var originIds = origin.Select(c => c.Candidate.EventId).ToHashSet();
      List<HeldEvent> receiver = [.. prefix.Where(h => !originIds.Contains(h.EventId)).DistinctBy(h => h.EventId)
        .OrderBy(h => _ordinalField(h.EventId))];
      var types = receiver.Select(h => EventTypeMatchingHelper.NormalizeTypeName(h.EventType)).ToHashSet(StringComparer.Ordinal);
      List<LegacyChildCandidate> copiesOfTypes = [.. origin.Select(c => c.Candidate).DistinctBy(c => c.EventId)
        .Where(c => types.Contains(EventTypeMatchingHelper.NormalizeTypeName(c.EventType)))
        .OrderBy(c => _ordinalField(c.EventId))];
      if (_correspondingCopies(receiver, copiesOfTypes, heldIds) is not (var own, var twins)) {
        continue;
      }
      for (var k = 0; k < receiver.Count; k++) {
        if (asked.Contains(receiver[k].EventId) && !twins.ContainsKey(receiver[k].EventId)) {
          matches[receiver[k].EventId] = own[k];
        }
      }
    }
    return matches;
  }

  /// <summary>
  /// #3242: whether two events are the same child of one composite by structure: the same composite prefix (the id's first
  /// 80 bits), the same ordinal field and the same version-free type. A receiver's legacy copy and the origin's copy of one
  /// child are the same child however their bodies differ. The receiver's rule reads the same structure in SQL
  /// (<c>_wh_origin_child_twin_held</c>, migration 1552), within one stream.
  /// </summary>
  /// <param name="eventId">One event's id.</param>
  /// <param name="eventType">Its stored type name.</param>
  /// <param name="otherId">The other event's id.</param>
  /// <param name="otherType">Its stored type name.</param>
  /// <returns>Whether they are the same child.</returns>
  /// <docs>resilience/legacy-composite-children#a-duplicate-is-recognized-by-structure</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByCorrespondence_AnOriginCopyOfAnotherChild_SetsNothingAsideAsync</tests>
  internal static bool SameChild(Guid eventId, string eventType, Guid otherId, string otherType) =>
    _prefix(eventId) == _prefix(otherId) && _ordinalField(eventId) == _ordinalField(otherId)
    // Both sides version-free, as _corresponds compares them.
    && StringComparer.Ordinal.Equals(EventTypeMatchingHelper.NormalizeTypeName(eventType), EventTypeMatchingHelper.NormalizeTypeName(otherType));

  // The origin's copies the receiver's children correspond to, rank for rank, and the duplicates among the receiver's
  // children (each to the copy it duplicates); null when they do not correspond exactly.
  private static (List<LegacyChildCandidate> Own, Dictionary<Guid, LegacyChildCandidate> Twins)? _correspondingCopies(
      List<HeldEvent> receiver, List<LegacyChildCandidate> copiesOfTypes, HashSet<Guid> heldIds) {
    List<LegacyChildCandidate> own = [.. copiesOfTypes.Where(c => !heldIds.Contains(c.EventId))];
    if (_corresponds(receiver, own)) {
      return (own, []);
    }
    // #3242: a legacy child beside the origin's copy of the same child, which the receiver holds too, is a duplicate.
    // Tried only when the exact correspondence fails: an event the origin emitted while handling a child keeps the
    // composite's prefix too, and one the receiver holds is left out of both sides, as before.
    var twins = _twins(receiver, [.. copiesOfTypes.Where(c => heldIds.Contains(c.EventId))]);
    var twinIds = twins.Values.Select(c => c.EventId).ToHashSet();
    own = [.. copiesOfTypes.Where(c => !heldIds.Contains(c.EventId) || twinIds.Contains(c.EventId))];
    return twins.Count > 0 && _corresponds(receiver, own) && _twinsAtTheirRanks(receiver, own, twins) ? (own, twins) : null;
  }

  // #3242: per legacy child of the receiver, the one copy of the origin's it also holds that is the same child; none where
  // two held copies are (two events at one ordinal cannot be told apart).
  private static Dictionary<Guid, LegacyChildCandidate> _twins(List<HeldEvent> receiver, List<LegacyChildCandidate> heldCopies) {
    var twins = new Dictionary<Guid, LegacyChildCandidate>();
    foreach (var child in receiver) {
      List<LegacyChildCandidate> same = [.. heldCopies.Where(c => SameChild(child.EventId, child.EventType, c.EventId, c.EventType)).Take(2)];
      if (same.Count == 1) {
        twins[child.EventId] = same[0];
      }
    }
    return twins;
  }

  // #3242: each duplicate sits at the rank of the copy it duplicates, so setting it aside shifts no other child's rank.
  private static bool _twinsAtTheirRanks(List<HeldEvent> receiver, List<LegacyChildCandidate> origin,
      Dictionary<Guid, LegacyChildCandidate> twins) {
    for (var k = 0; k < receiver.Count; k++) {
      if (twins.TryGetValue(receiver[k].EventId, out var twin) && origin[k].EventId != twin.EventId) {
        return false;
      }
    }
    return true;
  }

  // Same count; the same type at every rank in ordinal order; no ordinal field twice on either side; the receiver's ordinal
  // at or past the origin's by a lead that never falls back (nulls before a child only ever add to the receiver's count).
  private static bool _corresponds(List<HeldEvent> receiver, List<LegacyChildCandidate> origin) {
    if (receiver.Count != origin.Count || !receiver.Select(h => EventTypeMatchingHelper.NormalizeTypeName(h.EventType))
        .SequenceEqual(origin.Select(c => EventTypeMatchingHelper.NormalizeTypeName(c.EventType)), StringComparer.Ordinal)) {
      return false;
    }
    var lead = 0;
    for (var k = 0; k < receiver.Count; k++) {
      var theirs = _ordinalField(receiver[k].EventId);
      var ours = _ordinalField(origin[k].EventId);
      var repeated = k > 0 && (theirs == _ordinalField(receiver[k - 1].EventId) || ours == _ordinalField(origin[k - 1].EventId));
      if (repeated || theirs - ours < lead) {
        return false;
      }
      lead = theirs - ours;
    }
    return true;
  }

  // Every candidate's recomputed pre-#2266 id, per composite; null where two candidates recompute one id.
  private static Dictionary<Guid, LegacyChildCandidate?> _byLegacyId(
      IEnumerable<LegacyChildCandidate> candidates, Func<string, IReadOnlyList<string>> legacyTypeName) {
    var byLegacyId = new Dictionary<Guid, LegacyChildCandidate?>();
    var children = candidates
      .DistinctBy(c => c.EventId)
      .Where(c => c.CausationId is { } cause && _prefix(cause) == _prefix(c.EventId))
      .GroupBy(c => c.CausationId!.Value);
    foreach (var composite in children) {
      var saturated = 0;
      foreach (var child in composite.OrderBy(c => c.CommitSequence ?? long.MaxValue)) {
        var field = _ordinalField(child.EventId);
        var ordinal = field < SATURATED_ORDINAL ? field : SATURATED_ORDINAL + saturated++;
        foreach (var name in legacyTypeName(child.EventType)) {
          var legacyId = CompositeChildIdentity.LegacyForChild(composite.Key, ordinal, name);
          // Another candidate recomputing the same id makes it ambiguous; the same one under a second rendering does not.
          byLegacyId[legacyId] = byLegacyId.TryGetValue(legacyId, out var prior) && !ReferenceEquals(prior, child) ? null : child;
        }
      }
    }
    return byLegacyId;
  }

  // The composite's first 80 bits as a derived id keeps them: the version nibble and the variant bits are the derived
  // id's own, so they are left out.
  private static (ulong High, ushort Low) _prefix(Guid id) {
    Span<byte> bytes = stackalloc byte[16];
    id.TryWriteBytes(bytes, bigEndian: true, out _);
    bytes[6] &= 0x0F;
    bytes[8] &= 0x3F;
    return (BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]));
  }

  // Bits 80 to 91: the ordinal field DerivedIdentity writes.
  private static int _ordinalField(Guid id) {
    Span<byte> bytes = stackalloc byte[16];
    id.TryWriteBytes(bytes, bigEndian: true, out _);
    return (bytes[10] << 4) | (bytes[11] >> 4);
  }
}
