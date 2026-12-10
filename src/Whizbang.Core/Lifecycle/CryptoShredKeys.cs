// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// What <see cref="Disposition.CryptoShred"/> asks before it lets data go (#2980), the same for the prefix truncate, the
/// ephemeral reaper and the whole-stream disposition: whether the events about to go still hold data nobody erased.
/// </summary>
/// <remarks>
/// A subject's data is shredded by destroying its keys (the erase API); once every key the events' protected members are
/// sealed under is destroyed, what is left of them is unreadable and may go as a delete goes. Until then, or when that
/// cannot be told (no key store registered, an event of a protected type that cannot be read), the data stays. A key store
/// that does not answer throws: unavailable is not erased.
/// </remarks>
/// <docs>fundamentals/events/stream-end-of-life#dispositions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamPrefixTruncatorCryptoShredTests.cs</tests>
internal static class CryptoShredKeys {
  /// <summary>
  /// How many keys the protected events among <paramref name="targets"/> are sealed under that are not destroyed, or the
  /// number of those events when that cannot be told; 0 when the data may go.
  /// </summary>
  internal static async Task<int> LiveAsync(
      IServiceProvider services, IReadOnlyList<EphemeralDestructionTarget> targets, CancellationToken cancellationToken) {
    List<Type> protectedEvents = [.. ProtectedTypes.Types().Where(static t => !ProtectedTypes.IsDocument(t))];
    var lookup = EventTypeMatchingHelper.BuildTypeLookup(protectedEvents);
    var protectedTargets = targets.Count(t => EventTypeMatchingHelper.TryResolveType(lookup, t.EventType, out _));
    if (protectedTargets == 0) {
      return 0;
    }
    var envelopes = await DestructionStageReceptors.LoadAsync(services, targets, lookup, cancellationToken).ConfigureAwait(false);
    List<SubjectKeyRef> refs = [.. envelopes
      .SelectMany(static e => ProtectedTypes.ReadRefsFor(e.Payload.GetType(), ProtectedTypes.SubjectIdsOf(e.Payload)!))
      .Distinct()];
    return envelopes.Count < protectedTargets || services.GetService<ISubjectKeyStore>() is not { } keys
      ? protectedTargets
      : (await keys.GetManyAsync(refs, cancellationToken).ConfigureAwait(false)).Count;
  }
}
