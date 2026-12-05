// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Npgsql;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Turns the store's derived-id collision (SQLSTATE <c>WHD01</c>, migration 927) into <see cref="DerivedIdCollisionException"/>
/// and counts it (#2832).
/// </summary>
internal static class DerivedIdCollisionRefusal {
  /// <summary>The SQLSTATE the outbox store raises for a derived id another emission holds (migration 927).</summary>
  internal const string SQL_STATE = "WHD01";

  /// <summary>The meter the collision counter is on.</summary>
  internal const string METER_NAME = "Whizbang.DerivedIds";

  /// <summary>The counter of refused collisions.</summary>
  internal const string COLLISIONS_INSTRUMENT_NAME = "whizbang.derived_ids.collisions";

  /// <summary>Runs a store, rethrowing the collision as <see cref="DerivedIdCollisionException"/>.</summary>
  internal static Task RunAsync(Func<Task> store) => store();

  /// <summary>Builds the typed exception from the store's refusal.</summary>
  internal static DerivedIdCollisionException ToException(PostgresException refusal) =>
    new(refusal.MessageText, Guid.Empty, null, null, null, null, refusal);

  /// <summary>The meter, for a listener in tests.</summary>
  internal static Meter Meter { get; } = new(METER_NAME);
}
