// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.ComponentModel;

namespace Whizbang.Core.Archival;

/// <summary>
/// The stream types whose streams are runs (#2765): a stream that stays open until the framework that owns it takes a
/// retained closed claim (<see cref="RunStreamDeclaration.ClosedClaimKeyPrefix"/> followed by the stream id), such as a
/// saga run's stream. Registered when the assembly that declares the run loads (the saga generator emits the call for every
/// <c>[Saga]</c>), so no host configures them.
/// </summary>
/// <remarks>
/// A run's own events must always land, so <see cref="StreamLifecycleOptions"/> gives each run stream type
/// <see cref="AppendToArchivedPolicy.AutoRestore"/> before configuration binds (an explicit
/// <c>Whizbang:StreamLifecycle:Types:&lt;StreamType&gt;:AppendToArchived</c> still wins), and the end-of-life policy never
/// picks an open run for a trigger that ends the whole stream: an open run that has gone quiet is the stall its own
/// watchdog and deadline resolve, not the end of its life.
/// </remarks>
/// <docs>fundamentals/events/archive-store#run-streams</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs</tests>
public static class RunStreamDeclarations {
  private static readonly ConcurrentDictionary<RunStreamDeclaration, byte> _declarations = new();

  /// <summary>
  /// Registers a run stream type with one run's closed claim prefix. Called by the saga generator's code and by a hand-written
  /// saga's registration. Several runs can share a stream type (sagas sharing one initiated event, #2772): each distinct
  /// prefix is kept, and a run of the type is closed once any of them exists for it. Registering the same pair again does
  /// nothing.
  /// </summary>
  /// <param name="declaration">The declaration.</param>
  /// <exception cref="ArgumentNullException"><paramref name="declaration"/> is null.</exception>
  /// <exception cref="ArgumentException">The stream type or the closed claim prefix is blank.</exception>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register(RunStreamDeclaration declaration) {
    ArgumentNullException.ThrowIfNull(declaration);
    if (string.IsNullOrWhiteSpace(declaration.StreamType) || string.IsNullOrWhiteSpace(declaration.ClosedClaimKeyPrefix)) {
      throw new ArgumentException(
        $"A run stream declaration needs a stream type and a closed claim prefix; got '{declaration.StreamType}' and '{declaration.ClosedClaimKeyPrefix}'.",
        nameof(declaration));
    }
    _declarations.TryAdd(declaration, 0);
  }

  /// <summary>Every registered run stream type and closed claim prefix, ordered by stream type, then by prefix.</summary>
  /// <returns>The declarations: one per distinct pair, so a stream type shared by several runs appears once per prefix.</returns>
  public static IReadOnlyList<RunStreamDeclaration> All() =>
    [.. _declarations.Keys.OrderBy(d => d.StreamType, StringComparer.Ordinal).ThenBy(d => d.ClosedClaimKeyPrefix, StringComparer.Ordinal)];
}

/// <summary>One run of a run stream type (#2765), as the framework that owns the run registers it: a stream type shared by
/// several runs (#2772) has one declaration per run.</summary>
/// <param name="StreamType">The stream type as the lifecycle ledger records it: the CLR name, without its assembly, of the
/// event that opens a run.</param>
/// <param name="ClosedClaimKeyPrefix">The key of a run's retained closed claim, up to the stream id: a run whose stream id
/// is <c>s</c> is closed once the claim <c>ClosedClaimKeyPrefix + s</c> exists.</param>
/// <docs>fundamentals/events/archive-store#run-streams</docs>
public sealed record RunStreamDeclaration(string StreamType, string ClosedClaimKeyPrefix);
