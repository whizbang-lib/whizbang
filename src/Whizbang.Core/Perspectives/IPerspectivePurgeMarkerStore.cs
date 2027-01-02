// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Records which streams a perspective has purged, so a purged row stays purged.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ModelAction.Purge"/> removes a perspective row and leaves nothing behind. Without a record of the
/// purge, the next event on the stream finds no row, is applied to an empty model, and a create-or-update Apply
/// builds a mostly default row that then shows in grids and counts. The generated runner writes a marker when an
/// Apply purges and consults it when the row is missing: a marked stream skips its later events (logged, and
/// counted in <c>whizbang.perspective.purged_events_skipped</c>) unless an Apply returns
/// <see cref="ModelAction.Resurrect"/>, which recreates the row and clears the marker.
/// </para>
/// <para>
/// The marker is consulted only when the row is missing, and a marker only exists after a purge, so a stream
/// that was never purged, new or live, is never affected and the steady state pays nothing. Live drain, rewind
/// and rebuild consult it the same way. An operator purge (<see cref="Whizbang.Core.Messaging.IStreamPurger"/>)
/// marks a stream for every perspective at once with <see cref="PerspectivePurgeMarkers.ALL_PERSPECTIVES"/>.
/// </para>
/// <para>
/// The runner writes the marker <em>before</em> it removes the row and clears it only <em>after</em> it writes
/// the resurrected row, so a crash between the two leaves a marker on a live row rather than a missing row without a
/// marker. The runner never consults a live row's marker. The maintenance cycle does (#2294), and a stale marker is
/// why it reads one narrowly: a marker covers only the ephemeral bodies at or before its purge event (the row's
/// previous life), never the later bodies a resurrected row is built from, and the cursor and snapshots of a purged
/// row are removed only when its table holds no row for the stream.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PurgeStaysPurgedTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePurgeMarkerStoreTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedRowEphemeralHistorySqlTests.cs:Reap_AStaleMarkerOnAResurrectedRow_CoversOnlyTheBodiesAtOrBeforeThePurgeAsync</tests>
public interface IPerspectivePurgeMarkerStore {
  /// <summary>
  /// Whether the stream is purged for the perspective: a marker for that perspective, or one for every
  /// perspective (<see cref="PerspectivePurgeMarkers.ALL_PERSPECTIVES"/>), exists.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective, as the runner names it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  Task<bool> IsPurgedAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default);

  /// <summary>
  /// The streams among <paramref name="streamIds"/> that are purged for the perspective: <see cref="IsPurgedAsync"/> for
  /// many streams at once, which a set-based batch asks for every stream whose row it found missing
  /// (<see cref="IPerspectiveStateSource"/>). The default asks each stream on its own.
  /// </summary>
  /// <param name="streamIds">The streams.</param>
  /// <param name="perspectiveName">The perspective, as the runner names it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The purged streams.</returns>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/BatchedPerspectiveStateSourceTests.cs:PurgedAmongAsync_Default_AsksEachStreamAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePurgeMarkerStoreTests.cs:PurgedAmongAsync_AnswersEveryStreamInOneQueryAsync</tests>
  async Task<IReadOnlySet<Guid>> PurgedAmongAsync(
      IReadOnlyCollection<Guid> streamIds, string perspectiveName, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streamIds);
    var purged = new HashSet<Guid>();
    foreach (var streamId in streamIds) {
      if (await IsPurgedAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false)) {
        purged.Add(streamId);
      }
    }
    return purged;
  }

  /// <summary>Records that the perspective purged the stream. Idempotent: a second purge refreshes the marker.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective, as the runner names it.</param>
  /// <param name="purgeEventId">The event whose Apply purged, when one did.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  Task MarkPurgedAsync(Guid streamId, string perspectiveName, Guid? purgeEventId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Writes the purge markers a row purged before markers existed never got (#2314): for at most
  /// <paramref name="batchSize"/> (stream, perspective) pairs whose row is missing, which carry no marker and have no work
  /// pending, and whose cursor's last event is one of <paramref name="purgingTypes"/> for that perspective (an event type
  /// whose Apply can only purge). The marker names that event. A pair whose last event could have left the row in place
  /// is never marked: a wrong marker makes the runner skip the stream's later events. The default writes none.
  /// </summary>
  /// <param name="purgingTypes">(perspective name, event type) pairs, the type in the event store's form.</param>
  /// <param name="batchSize">The most pairs examined in one call.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The markers written.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.cs</tests>
  Task<int> BackfillMarkersAsync(
      IReadOnlyList<(string PerspectiveName, string EventType)> purgingTypes, int batchSize,
      CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// How many pairs, up to <paramref name="cap"/>, the backfill leaves unmarked although their row is missing: settled,
  /// with no marker, and a cursor whose last event is not one of <paramref name="purgingTypes"/> (#2314). They keep their
  /// cursor and snapshots; the count makes them visible. The default counts none.
  /// </summary>
  /// <param name="purgingTypes">(perspective name, event type) pairs, the type in the event store's form.</param>
  /// <param name="cap">The most pairs counted.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pairs counted, at most <paramref name="cap"/>.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.cs</tests>
  Task<long> CountUnmarkedRowlessPairsAsync(
      IReadOnlyList<(string PerspectiveName, string EventType)> purgingTypes, int cap,
      CancellationToken cancellationToken = default) => Task.FromResult(0L);

  /// <summary>
  /// Takes the purge marker backfill on by one page (#3396). A store that keeps its place reads the next
  /// <paramref name="pageSize"/> cursors after it, and once finished reads none, in any process, until
  /// <paramref name="purgingTypes"/> change. The default keeps no place: it writes the next markers with
  /// <see cref="BackfillMarkersAsync"/>, and once there are none counts the rows left with
  /// <see cref="CountUnmarkedRowlessPairsAsync"/>.
  /// </summary>
  /// <param name="purgingTypes">(perspective name, event type) pairs, the type in the event store's form.</param>
  /// <param name="pageSize">The most cursors read.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the page did, and whether the backfill is finished.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-marker-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.Pages.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PurgeMarkerBackfillStepTests.cs</tests>
  async Task<PurgeMarkerBackfillPage> BackfillPageAsync(
      IReadOnlyList<(string PerspectiveName, string EventType)> purgingTypes, int pageSize,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(purgingTypes);
    var marked = purgingTypes.Count == 0 ? 0 : await BackfillMarkersAsync(purgingTypes, pageSize, cancellationToken).ConfigureAwait(false);
    return marked > 0
      ? new PurgeMarkerBackfillPage(marked, 0, Finished: false)
      : new PurgeMarkerBackfillPage(0,
        await CountUnmarkedRowlessPairsAsync(purgingTypes, Workers.PurgeMarkerBackfillStep.COUNT_CAP, cancellationToken).ConfigureAwait(false),
        Finished: true);
  }

  /// <summary>
  /// Forgets the perspective's purge of the stream after an Apply resurrected it. A marker for every
  /// perspective is left in place: it still governs the others, and this perspective's row now exists.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective, as the runner names it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  Task ClearAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default);
}

/// <summary>What one page of the purge marker backfill did (#3396).</summary>
/// <param name="Marked">The markers written.</param>
/// <param name="LeftUnmarked">
/// On the page that finishes the backfill, how many missing rows it left unmarked because nothing proves they were purged;
/// 0 on every other page, and when it had finished before.
/// </param>
/// <param name="Finished">Whether nothing is left to read.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#purge-marker-backfill</docs>
public readonly record struct PurgeMarkerBackfillPage(int Marked, long LeftUnmarked, bool Finished);

/// <summary>Names shared by every <see cref="IPerspectivePurgeMarkerStore"/>.</summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
public static class PerspectivePurgeMarkers {
  /// <summary>
  /// The perspective name of a marker that applies to every perspective: an operator purge removed the whole
  /// stream. No perspective is named <c>*</c>.
  /// </summary>
  public const string ALL_PERSPECTIVES = "*";
}
