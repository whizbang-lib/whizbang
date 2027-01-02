// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Gives stored superseding types a layout (#2435), for tests that run the superseded-event reaper without a host: the
/// host writes <c>wh_supersede_layouts</c> from its declarations and configuration, and a type with no row there keeps
/// its older copies whole.
/// </summary>
internal static class SupersedeLayoutSql {
  /// <summary><c>SupersedeLayout.EnvelopeOnly</c>, as the table stores it.</summary>
  internal const short ENVELOPE_ONLY = 3;

  /// <summary><c>SupersedeLayout.RemoveOlder</c>, as the table stores it.</summary>
  internal const short REMOVE_OLDER = 5;

  /// <summary>
  /// Gives every superseding type the store holds an event of, and that has no layout yet, <c>RemoveOlder</c>: the layout
  /// every type had before layouts existed. One statement with no parameters, so a harness that takes SQL text can run it.
  /// </summary>
  internal const string REMOVE_OLDER_FOR_STORED_TYPES = """
    INSERT INTO wh_supersede_layouts (event_type, layout)
    SELECT DISTINCT es.event_type, 5::smallint FROM wh_event_store es WHERE COALESCE(es.flags, 0) & 128 <> 0
    ON CONFLICT (event_type) DO NOTHING
    """;

  /// <summary>
  /// The reaper over every stored superseding type as <c>RemoveOlder</c>: what <c>wh_reap_superseded_events(5000)</c> did
  /// alone before layouts existed. The first statement returns no rows, so a reader or a scalar reads the reaper's.
  /// </summary>
  internal const string REAP = REMOVE_OLDER_FOR_STORED_TYPES + "; SELECT * FROM wh_reap_superseded_events(5000)";

  /// <summary><see cref="REAP"/>, returning the rows the reaper removed.</summary>
  internal const string REAP_COUNT = REMOVE_OLDER_FOR_STORED_TYPES + "; SELECT rows_affected FROM wh_reap_superseded_events(5000)";

  /// <summary>Runs <see cref="REMOVE_OLDER_FOR_STORED_TYPES"/>.</summary>
  internal static async Task RemoveOlderForStoredTypesAsync(NpgsqlConnection connection) {
    await using var command = connection.CreateCommand();
    command.CommandText = REMOVE_OLDER_FOR_STORED_TYPES;
    _ = await command.ExecuteNonQueryAsync();
  }

  /// <summary>Gives each of <paramref name="eventTypes"/> the <paramref name="layout"/>, replacing the one it has.</summary>
  internal static async Task SetAsync(NpgsqlConnection connection, short layout, params string[] eventTypes) {
    await using var command = connection.CreateCommand();
    command.CommandText = """
      INSERT INTO wh_supersede_layouts (event_type, layout)
      SELECT t, @layout FROM unnest(@types::text[]) AS t
      ON CONFLICT (event_type) DO UPDATE SET layout = EXCLUDED.layout
      """;
    command.Parameters.AddWithValue(nameof(layout), layout);
    command.Parameters.AddWithValue("types", eventTypes);
    _ = await command.ExecuteNonQueryAsync();
  }
}
