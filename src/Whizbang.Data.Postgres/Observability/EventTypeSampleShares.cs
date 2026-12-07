// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres.Observability;

/// <summary>RED stub (#2912): every table at the share asked for.</summary>
internal static class EventTypeSampleShares {
  internal static double For(double askedPercent, int maxRows, double estimatedRows) {
    _ = maxRows;
    _ = estimatedRows;
    return askedPercent;
  }

  internal static Task<(double Body, double Pointer, double Outbox)> ReadAsync(
      NpgsqlConnection connection, string quotedSchema, EventTypeSampleRequest request, CancellationToken ct = default) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(quotedSchema);
    ct.ThrowIfCancellationRequested();
    return Task.FromResult((request.SamplePercent, request.SamplePercent, request.SamplePercent));
  }
}
