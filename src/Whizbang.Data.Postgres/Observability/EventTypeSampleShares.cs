// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres.Observability;

/// <summary>
/// The share of each table one event-type sample reads (#2912): the share asked for, or less, so that each table is read
/// for about <see cref="EventTypeSampleRequest.MaxRows"/> rows by the catalog's row estimate.
/// </summary>
/// <remarks>
/// <para>
/// A fixed share of the pages reads a number of rows that grows with the table: one percent of a large store was tens
/// of thousands of rows, each body then looked up in the event store by its key, and over a minute of random reads per
/// sample. The share is bounded from <c>pg_class.reltuples</c>, a catalog read that costs nothing, so a sample reads
/// about the same number of rows however large the store grows. A table the catalog has no estimate for (never analyzed,
/// or empty) is read at the share asked for. Each part is then extrapolated from its own table's share.
/// </para>
/// </remarks>
/// <docs>operations/observability/metrics#event-type-bytes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventTypeSampleSharesTests.cs</tests>
internal static class EventTypeSampleShares {
  /// <summary>
  /// The share of a table of <paramref name="estimatedRows"/> rows that reads about <paramref name="maxRows"/> of them,
  /// never more than <paramref name="askedPercent"/>; the share asked for where there is no estimate.
  /// </summary>
  internal static double For(double askedPercent, int maxRows, double estimatedRows) =>
    estimatedRows <= 0 ? askedPercent : Math.Min(askedPercent, 100d * maxRows / estimatedRows);

  /// <summary>
  /// The shares of the three tables the sample reads (the bodies, the pointers and the outbox), from the catalog's row
  /// estimates in <paramref name="quotedSchema"/>.
  /// </summary>
  internal static async Task<(double Body, double Pointer, double Outbox)> ReadAsync(
      NpgsqlConnection connection, string quotedSchema, EventTypeSampleRequest request, CancellationToken ct = default) {
    await using var cmd = new WhizbangNpgsqlCommand("""
      SELECT COALESCE((SELECT c.reltuples FROM pg_catalog.pg_class c WHERE c.oid = to_regclass(@body)), -1)::DOUBLE PRECISION,
             COALESCE((SELECT c.reltuples FROM pg_catalog.pg_class c WHERE c.oid = to_regclass(@pointer)), -1)::DOUBLE PRECISION,
             COALESCE((SELECT c.reltuples FROM pg_catalog.pg_class c WHERE c.oid = to_regclass(@outbox)), -1)::DOUBLE PRECISION
      """, connection);
    cmd.Parameters.AddWithValue("body", quotedSchema + ".wh_event_body");
    cmd.Parameters.AddWithValue("pointer", quotedSchema + ".wh_event_store");
    cmd.Parameters.AddWithValue("outbox", quotedSchema + ".wh_outbox");
    await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
    await reader.ReadAsync(ct).ConfigureAwait(false);
    return (For(request.SamplePercent, request.MaxRows, reader.GetDouble(0)),
      For(request.SamplePercent, request.MaxRows, reader.GetDouble(1)),
      For(request.SamplePercent, request.MaxRows, reader.GetDouble(2)));
  }
}
