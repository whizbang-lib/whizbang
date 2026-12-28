// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Archival;

/// <summary>
/// How streams end. Bound from <c>Whizbang:StreamLifecycle</c>: <c>FinalizeGrace</c> and <c>SweepBatchSize</c> (#1734), <c>MaxStreamsInFlight</c> (#3379), <c>EndedRunGrace</c> (#3355),
/// <c>Enabled</c> (#1740), <c>MaxRestoresForWaitingAppends</c> (#2802), and per stream type <c>Whizbang:StreamLifecycle:Types:&lt;StreamType&gt;:AppendToArchived</c>
/// (<c>Whizbang__StreamLifecycle__Types__&lt;StreamType&gt;__AppendToArchived</c>) and the end-of-life policy's
/// <c>IdleTtl</c>, <c>MaxAge</c>, <c>KeepTailVersions</c>, <c>TenantByteCap</c> and <c>Action</c> (#1740).
/// </summary>
/// <docs>fundamentals/events/archive-store#the-policy-per-stream-type</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/StreamLifecycleOptionsBinderTests.cs</tests>
public sealed class StreamLifecycleOptions {
  /// <summary>The configuration section the options bind from.</summary>
  public const string SECTION = "Whizbang:StreamLifecycle";

  /// <summary>
  /// The settings of each stream type, keyed by the stream type as the lifecycle ledger records it: the type name of the
  /// stream's first event, without its assembly. A type not listed takes the defaults.
  /// </summary>
  public Dictionary<string, StreamTypeLifecycleOptions> Types { get; } = new(StringComparer.Ordinal);

  /// <summary>
  /// How long a sealed stream stays hot before its disposition runs (#1734), counted from the later of the seal and the
  /// first maintenance cycle that sees it (<c>Whizbang__StreamLifecycle__FinalizeGrace</c>). Default 7 days; zero disposes on the next
  /// maintenance cycle after the seal is seen.
  /// </summary>
  public TimeSpan FinalizeGrace { get; set; } = TimeSpan.FromDays(7);

  /// <summary>
  /// The most streams one maintenance cycle schedules, and the most it disposes of (#1734)
  /// (<c>Whizbang__StreamLifecycle__SweepBatchSize</c>). Default 500.
  /// </summary>
  public int SweepBatchSize { get; set; } = 500;

  /// <summary>The default of <see cref="MaxStreamsInFlight"/>.</summary>
  public const int DEFAULT_MAX_STREAMS_IN_FLIGHT = 8;

  /// <summary>
  /// The most streams the disposition step has in flight at once (#3379)
  /// (<c>Whizbang__StreamLifecycle__MaxStreamsInFlight</c>). Default 8; a whole number of 1 or more, and 1 disposes of one
  /// stream at a time. Only sending objects to storage overlaps: the database work of every stream runs one step after
  /// another on one connection, so a higher value never needs a larger connection pool. It needs memory for the events of
  /// that many streams, and has no effect where archives stay in the database.
  /// </summary>
  /// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/StreamLifecycleOptionsBinderTests.cs:MaxStreamsInFlight_DefaultsToEight_AndBindsAWholeNumberOfOneOrMoreAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionConcurrencyTests.cs:Uploads_OverlapUpToTheLimit_AndTheNextStreamStartsOnlyWhenOneEndsAsync</tests>
  public int MaxStreamsInFlight { get; set; } = DEFAULT_MAX_STREAMS_IN_FLIGHT;

  /// <summary>
  /// How long a run stream with no closed claim must have been quiet before the events on it are asked whether its run ended
  /// (#3355) (<c>Whizbang__StreamLifecycle__EndedRunGrace</c>). Default 7 days; above zero. A run that finished before the
  /// framework took closed claims has none, and is ended by its policy once its stream shows the ending, this long has passed
  /// since its newest append, and nothing is waiting to be done on it. A run that ends now is closed within minutes, so the
  /// grace only keeps the check from racing its closing; the policy's own triggers still decide when a stream goes.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/StreamLifecycleOptionsBinderTests.cs:EndedRunGrace_DefaultsToSevenDays_Binds_AndRefusesWhatCannotBeUsedAsync</tests>
  public TimeSpan EndedRunGrace { get; set; } = TimeSpan.FromDays(7);

  /// <summary>
  /// Whether the end-of-life policy triggers (<see cref="StreamTypeLifecycleOptions.IdleTtl"/>,
  /// <see cref="StreamTypeLifecycleOptions.MaxAge"/>, <see cref="StreamTypeLifecycleOptions.TenantByteCap"/> and
  /// <see cref="StreamTypeLifecycleOptions.KeepTailVersions"/>) are evaluated (#1740)
  /// (<c>Whizbang__StreamLifecycle__Enabled</c>). Default <see langword="false"/>. The disposition of sealed streams runs
  /// either way.
  /// </summary>
  public bool Enabled { get; set; }

  /// <summary>The default of <see cref="MaxRestoresForWaitingAppends"/>.</summary>
  public const int DEFAULT_MAX_RESTORES_FOR_WAITING_APPENDS = 3;

  /// <summary>
  /// The most times a stream is restored for the same waiting appends (#2802)
  /// (<c>Whizbang__StreamLifecycle__MaxRestoresForWaitingAppends</c>). Default 3; a whole number of 1 or more. An append to
  /// a stream archived under <see cref="AppendToArchivedPolicy.AutoRestore"/> waits for the stream's restore and is replayed
  /// once it is back; a stream restored this many times whose waiting appends were refused again each time is not restored
  /// again: its restore request fails and its waiting appends are held for review, with a message saying why, because
  /// something archives the stream again before they can land.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#restore-requests</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/StreamLifecycleOptionsBinderTests.cs:MaxRestoresForWaitingAppends_DefaultsToThree_AndBindsAWholeNumberOfOneOrMoreAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AStreamRestoredItsLimitOfTimesForTheSameWaitingAppend_IsHeldForReview_NotRestoredAgainAsync</tests>
  public int MaxRestoresForWaitingAppends { get; set; } = DEFAULT_MAX_RESTORES_FOR_WAITING_APPENDS;

  /// <summary>The <see cref="StreamTypeLifecycleOptions.Action"/> of <paramref name="streamType"/>, or
  /// <see cref="StreamLifecycleAction.Archive"/> for a type not listed or with no type.</summary>
  /// <param name="streamType">The stream type as the lifecycle ledger records it.</param>
  /// <returns>The action.</returns>
  public StreamLifecycleAction ActionFor(string? streamType) =>
    streamType is not null && Types.TryGetValue(streamType, out var type) ? type.Action : StreamLifecycleAction.Archive;

  /// <summary>
  /// Every listed stream type that sets at least one end-of-life trigger, ordered by type, as the disposition step passes
  /// them to the ledger (#1740).
  /// </summary>
  /// <returns>One entry per type with a trigger.</returns>
  public IReadOnlyList<StreamEndOfLifePolicy> EndOfLifePolicies() =>
    [.. Types
      .Where(t => t.Value.IdleTtl.HasValue || t.Value.MaxAge.HasValue || t.Value.KeepTailVersions.HasValue || t.Value.TenantByteCap.HasValue)
      .OrderBy(t => t.Key, StringComparer.Ordinal)
      .Select(t => new StreamEndOfLifePolicy(t.Key, t.Value.IdleTtl, t.Value.MaxAge, t.Value.KeepTailVersions, t.Value.TenantByteCap, t.Value.Action) {
        ClosedClaimKeyPrefixes = t.Value.ClosedClaimKeyPrefixes,
        RunEndings = t.Value.RunEndings,
      })];

  /// <summary>Every listed stream type's append-to-archived policy, ordered by type, as the write paths store it.</summary>
  /// <returns>One entry per listed type.</returns>
  public IReadOnlyList<StreamTypePolicy> AppendToArchivedPolicies() =>
    [.. Types.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => new StreamTypePolicy(t.Key, t.Value.AppendToArchived))];
}

/// <summary>The lifecycle settings of one stream type.</summary>
/// <docs>fundamentals/events/archive-store#the-policy-per-stream-type</docs>
public sealed class StreamTypeLifecycleOptions {
  /// <summary>What an append to an archived stream of this type does. Default <see cref="AppendToArchivedPolicy.Refuse"/>.</summary>
  public AppendToArchivedPolicy AppendToArchived { get; set; } = AppendToArchivedPolicy.Refuse;

  /// <summary>
  /// Acts on a stream of this type once nothing has been appended to it for this long (#1740), counted from the end of
  /// the UTC hour of its newest append. Unset: no idle trigger.
  /// </summary>
  public TimeSpan? IdleTtl { get; set; }

  /// <summary>Acts on a stream of this type once this long has passed since its first append (#1740). Unset: no age trigger.</summary>
  public TimeSpan? MaxAge { get; set; }

  /// <summary>
  /// Keeps at most this many of a stream's newest versions hot (#1740): the prefix before them is archived, compacted or
  /// discarded by <see cref="Action"/>. Unset: no version cap.
  /// </summary>
  public long? KeepTailVersions { get; set; }

  /// <summary>
  /// The most bytes (the ledger's <c>approx_bytes</c>) the open streams of this type may hold per tenant (#1740); beyond it
  /// the least recently appended streams are acted on until the rest fit. Unset: no cap.
  /// </summary>
  public long? TenantByteCap { get; set; }

  /// <summary>What happens to a stream of this type at its end of life (#1740). Default <see cref="StreamLifecycleAction.Archive"/>.</summary>
  public StreamLifecycleAction Action { get; set; } = StreamLifecycleAction.Archive;

  /// <summary>
  /// When the type is a run stream (<see cref="RunStreamDeclarations"/>, #2765), the keys of a run's retained closed claim up
  /// to the stream id, one per run that shares the type (#2772), ordered and without duplicates: a run is closed once any
  /// of them followed by its stream id exists. Empty for any other type. Set from the registered runs, never from
  /// configuration.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#run-streams</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs</tests>
  public IReadOnlyList<string> ClosedClaimKeyPrefixes { get; internal set; } = [];

  /// <summary>
  /// When the type is a run stream, the events that end a run or open it again (#3355), which show that a run with no closed
  /// claim ended. Empty for any other type. Set from the registered runs, never from configuration.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:ApplyRunEndings_GivesEachRunTypeItsEndings_AndItsPolicyCarriesThemAsync</tests>
  public IReadOnlyList<RunEndingEvent> RunEndings { get; internal set; } = [];
}

/// <summary>One stream type's end-of-life triggers and action (#1740), as the disposition step passes them to the ledger.</summary>
/// <param name="StreamType">The stream type as the lifecycle ledger records it.</param>
/// <param name="IdleTtl">The idle trigger, or null.</param>
/// <param name="MaxAge">The age trigger, or null.</param>
/// <param name="KeepTailVersions">The version cap, or null.</param>
/// <param name="TenantByteCap">The per-tenant byte cap, or null.</param>
/// <param name="Action">What happens to a stream a trigger picks.</param>
/// <docs>fundamentals/events/stream-end-of-life#policies</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/StreamLifecycleOptionsBinderTests.cs</tests>
public sealed record StreamEndOfLifePolicy(
  string StreamType, TimeSpan? IdleTtl, TimeSpan? MaxAge, long? KeepTailVersions, long? TenantByteCap, StreamLifecycleAction Action) {
  /// <summary>
  /// When the type is a run stream (#2765), the keys of a run's retained closed claim up to the stream id, one per run that
  /// shares the type (#2772): an open run (none of <c>prefix + stream id</c> exists) is never picked by
  /// <see cref="IdleTtl"/>, <see cref="MaxAge"/> or <see cref="TenantByteCap"/>, which end the whole stream. Empty for any
  /// other type. Compared by value, so two policies with the same prefixes are equal.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#run-streams</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs</tests>
  public IReadOnlyList<string> ClosedClaimKeyPrefixes { get; init; } = [];

  /// <summary>
  /// When the type is a run stream, the events that end a run or open it again (#3355). Empty for any other type. Compared by
  /// value, like <see cref="ClosedClaimKeyPrefixes"/>.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:ApplyRunEndings_GivesEachRunTypeItsEndings_AndItsPolicyCarriesThemAsync</tests>
  public IReadOnlyList<RunEndingEvent> RunEndings { get; init; } = [];

  /// <summary>Whether <paramref name="other"/> is the same policy: the same members, closed claim prefixes and run endings, in order.</summary>
  /// <param name="other">The other policy.</param>
  /// <returns><see langword="true"/> when they are equal.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:EndOfLifePolicies_AreEqualByValue_IncludingTheirClosedClaimPrefixesAsync</tests>
  public bool Equals(StreamEndOfLifePolicy? other) =>
    other is not null && _members().Equals(other._members()) && ClosedClaimKeyPrefixes.SequenceEqual(other.ClosedClaimKeyPrefixes, StringComparer.Ordinal)
    && RunEndings.SequenceEqual(other.RunEndings);

  /// <inheritdoc />
  public override int GetHashCode() {
    var hash = new HashCode();
    hash.Add(_members());
    foreach (var prefix in ClosedClaimKeyPrefixes) {
      hash.Add(prefix, StringComparer.Ordinal);
    }
    foreach (var ending in RunEndings) {
      hash.Add(ending);
    }
    return hash.ToHashCode();
  }

  // The positional members, compared as one tuple so the comparison adds no branch of its own.
  private (string, TimeSpan?, TimeSpan?, long?, long?, StreamLifecycleAction) _members() =>
    (StreamType, IdleTtl, MaxAge, KeepTailVersions, TenantByteCap, Action);
}
