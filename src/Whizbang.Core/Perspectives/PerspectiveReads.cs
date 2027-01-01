// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// What an instance's perspectives read: the (perspective, event type) pairs of its registry, and one digest of them that its
/// heartbeat announces (<see cref="HeartbeatRequest.PerspectiveReads"/>). During a rolling deploy the instances of a service
/// read different pairs; once every live one announces the same digest, a pair none of them reads is read by nobody, and the
/// maintenance step removes its queued rows (#3478).
/// </summary>
/// <docs>fundamentals/perspectives/rewind#event-types-no-longer-read</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveReadsTests.cs</tests>
public static class PerspectiveReads {
  private static readonly ConditionalWeakTable<IPerspectiveRunnerRegistry, string> _digests = [];

  /// <summary>The pairs, each once, event types normalized as the store keeps them, in ordinal order.</summary>
  /// <param name="registry">The instance's perspectives.</param>
  /// <returns>The pairs.</returns>
  public static IReadOnlyList<(string Perspective, string EventType)> PairsOf(IPerspectiveRunnerRegistry registry) {
    ArgumentNullException.ThrowIfNull(registry);
    return [.. registry.GetRegisteredPerspectives()
      .SelectMany(static p => p.EventTypes.Select(e => (Perspective: p.ClrTypeName, EventType: EventTypeMatchingHelper.NormalizeTypeName(e))))
      .Distinct()
      .OrderBy(static p => p.Perspective, StringComparer.Ordinal)
      .ThenBy(static p => p.EventType, StringComparer.Ordinal)];
  }

  /// <summary>
  /// The digest of <see cref="PairsOf"/>, computed once per registry, since a registry is fixed when it is generated; null
  /// for a host without one, which announces nothing.
  /// </summary>
  /// <param name="registry">The instance's perspectives, or null.</param>
  /// <returns>The digest in lowercase hexadecimal, or null.</returns>
  public static string? DigestOf(IPerspectiveRunnerRegistry? registry) =>
    registry is null ? null : _digests.GetValue(registry, static r => {
      var pairs = new StringBuilder();
      foreach (var (perspective, eventType) in PairsOf(r)) {
        pairs.Append(perspective).Append('|').Append(eventType).Append('\n');
      }
      return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pairs.ToString())));
    });
}
