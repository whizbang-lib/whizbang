// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Settles each fetched perspective row the read returned without a body (#2591, #2435), the same way for both Postgres
/// drivers: a row whose event gave up its body to a newer copy of its key is given the body
/// <see cref="EventBodyResolver"/> resolves for it, with its marker context; every other one is named by why it cannot be
/// read: <see cref="StreamEventData.BODY_REAPED"/> for an ephemeral event, whose body the reap deleted past its retention
/// and which never comes back, and <see cref="StreamEventData.BODY_MISSING"/> for any other, whose body nothing in the
/// framework deletes.
/// </summary>
/// <remarks>
/// The drain's read returns a row whose body is gone with a NULL body and no flags, and its result cannot change under
/// its name, so those rows alone are read again here, through the one statement every read resolves a body with
/// (<see cref="EventBodyLocatorSql"/>): one probe by key per row without a body, and no query at all for a batch that has
/// none.
/// </remarks>
/// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyStreamReadTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperWorkCoordinatorWithDataTests.cs:GetStreamEventsAsync_AnEventWhoseBodyWasReaped_IsReadAsUnreadable_NextToAReadableOneAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersededMarkerReadTests.cs:TheDrainFetch_ReadsAMarkerAsTheNewerBody_WithTheMarkerContext_AndPassesOverOneItsTypeSkipsAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSupersededMarkerReadTests.cs:TheDrainFetch_ReadsAMarkerAsTheNewerBody_WithTheMarkerContextAsync</tests>
internal static class MissingEventBodySql {
  /// <summary>
  /// Returns <paramref name="rows"/> with each row a driver marked unreadable (any non-null
  /// <see cref="StreamEventData.UnreadableReason"/>) resolved or named; the same list when none is.
  /// </summary>
  internal static async Task<List<StreamEventData>> NameAsync(
      NpgsqlConnection connection, string prefix, List<StreamEventData> rows, SupersedeLayouts? layouts, ILogger logger,
      CancellationToken cancellationToken) {
    Guid[] withoutBody = [.. rows.Where(row => row.UnreadableReason is not null).Select(row => row.EventId).Distinct()];
    if (withoutBody.Length == 0) {
      return rows;
    }
    Dictionary<Guid, LocatedEventBody> located;
    await using (var cmd = connection.CreateCoordinatorCommand()) {
      located = await EventBodyLocatorSql.ResolveAsync(cmd, prefix, withoutBody, layouts, logger, cancellationToken).ConfigureAwait(false);
    }
    return rows.ConvertAll(row => row.UnreadableReason is null ? row : _settled(row, located[row.EventId]));
  }

  /// <summary>
  /// The rows of a read by event id that can be read (#2435): each row without a body of its own is given the body its
  /// locator resolves to, with the marker context, and a row that has none to give (a reaped body, a marker the read
  /// passes over) is left out.
  /// </summary>
  internal static async Task<List<StreamEventData>> ReadableAsync(
      NpgsqlConnection connection, string prefix, List<StreamEventData> rows, SupersedeLayouts? layouts, ILogger logger,
      CancellationToken cancellationToken) {
    var settled = await NameAsync(connection, prefix, rows, layouts, logger, cancellationToken).ConfigureAwait(false);
    return ReferenceEquals(settled, rows) ? rows : settled.FindAll(row => row.UnreadableReason is null);
  }

  private static StreamEventData _settled(StreamEventData row, LocatedEventBody located) {
    if (located.Body.Resolution == EventBodyResolution.Marker) {
      // The newer copy's body under the newer copy's type, at this row's own event, version and work row.
      return row with {
        EventData = located.Body.Data!,
        EventType = located.Body.EventType,
        BodyMarker = located.Body.Marker,
        UnreadableReason = null,
      };
    }
    if ((located.Stored.Flags & EventFlags.BodyNotInline) != 0) {
      return row with { UnreadableReason = StreamEventData.MARKER_PASSED_OVER };
    }
    return row with {
      UnreadableReason = (located.Stored.Flags & EventFlags.Ephemeral) != 0 ? StreamEventData.BODY_REAPED : StreamEventData.BODY_MISSING,
    };
  }
}
