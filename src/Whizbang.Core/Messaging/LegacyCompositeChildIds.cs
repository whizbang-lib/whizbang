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
/// One event an origin wrote under an asked id's composite prefix and ordinal (#2962), as
/// <c>wh_legacy_child_copies</c> returns it.
/// </summary>
/// <param name="AskedId">The asked id whose prefix and ordinal the event shares.</param>
/// <param name="Candidate">The event.</param>
/// <param name="Truncated">True when the read under the asked id stopped at its bound, so more events may share it.</param>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
internal sealed record LegacyChildCopy(Guid AskedId, LegacyChildCandidate Candidate, bool Truncated);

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
    return stored => EventTypeMatchingHelper.TryResolveType(lookup, stored, out var type) ? LegacyTypeName(type) : null;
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
  /// The event each asked id names by its composite prefix, its ordinal and the version-free type the asker stores it
  /// under (#2962), with no hash: the origin's copy of a composite child the asker derived another id for before #2266,
  /// whatever cause the copy's first hop records and whatever rendering of the type the asker hashed. Under one prefix and
  /// ordinal the origin can hold more than the child (an event derived from one of the composite's children keeps its first
  /// 80 bits; ordinals past the 12-bit field share it; one child can have been stored twice), so an asked id is named only
  /// when exactly one event there has its type and the read under it was not cut off at its bound.
  /// </summary>
  /// <param name="copies">The events the origin wrote at each asked id's prefix and ordinal (<c>wh_legacy_child_copies</c>).</param>
  /// <param name="askedTypes">Per asked id, the type the asker stores it under (<see cref="AskedTypesById"/>).</param>
  /// <returns>Per asked id that matched, the event it names.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByOrdinalAndType_TheRealShape_NamesTheOneCopyAtThePrefixOrdinalAndTypeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByOrdinalAndType_TwoCopiesOfTheAskedType_NameNeitherAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:MatchByOrdinalAndType_ACopyOfAnotherType_NamesNothing_AndTheAskedTypeDisambiguatesAsync</tests>
  internal static Dictionary<Guid, LegacyChildCandidate> MatchByOrdinalAndType(
      IEnumerable<LegacyChildCopy> copies, IReadOnlyDictionary<Guid, string> askedTypes) {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(askedTypes);
    var matches = new Dictionary<Guid, LegacyChildCandidate>();
    foreach (var asked in copies.GroupBy(c => c.AskedId)) {
      if (!askedTypes.TryGetValue(asked.Key, out var type) || asked.Any(c => c.Truncated)) {
        continue;
      }
      var wanted = EventTypeMatchingHelper.NormalizeTypeName(type);
      var prefix = _prefix(asked.Key);
      var ordinal = _ordinalField(asked.Key);
      var ofType = asked
        .Select(c => c.Candidate)
        .Where(c => _prefix(c.EventId) == prefix && _ordinalField(c.EventId) == ordinal
          && string.Equals(EventTypeMatchingHelper.NormalizeTypeName(c.EventType), wanted, StringComparison.Ordinal))
        .DistinctBy(c => c.EventId)
        .Take(2)
        .ToList();
      if (ofType.Count == 1) {
        matches[asked.Key] = ofType[0];
      }
    }
    return matches;
  }

  /// <summary>
  /// Per asked id, the version-free type the asker stores it under, from <see cref="RequestOriginPositions.AskedTypes"/>
  /// (#2962). An id named under more than one type keeps the first, which no asker sends; a group without ids names none.
  /// </summary>
  /// <param name="groups">The asker's groups, or null from an asker that predates them.</param>
  /// <returns>The lookup; empty without groups.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildIdsTests.cs:AskedTypesById_MapsEachAskedIdToItsGroupsType_FirstGroupWinningAsync</tests>
  internal static Dictionary<Guid, string> AskedTypesById(IReadOnlyList<AskedEventsOfType>? groups) {
    var byId = new Dictionary<Guid, string>();
    foreach (var group in groups ?? []) {
      foreach (var id in group.EventIds ?? []) {
        byId.TryAdd(id, group.EventType);
      }
    }
    return byId;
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
