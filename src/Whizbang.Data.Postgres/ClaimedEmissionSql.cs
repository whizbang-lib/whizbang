// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The statements both Postgres drivers' claim stores run against <c>wh_unique_emission_claims</c>, so the
/// two cannot drift: the same conflict rule, the same literal prefix matching, the same holder read.
/// </summary>
/// <remarks>
/// Each takes the table as the caller resolved and quoted it (the EF Core driver from its model's schema,
/// the Dapper driver from the connection's search path); every value is a parameter: <c>@key</c>,
/// <c>@eventId</c>, <c>@keys</c>, <c>@prefix</c>, <c>@before</c>, <c>@retained</c> and <c>@max</c>.
/// </remarks>
/// <docs>fundamentals/dispatcher/publish-once</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Dispatch/ClaimedEmissionStoreTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClaimedEmissionStoreTests.cs</tests>
internal static class ClaimedEmissionSql {

  /// <summary>Claims a key: one row affected when this caller won it, none when it was held.</summary>
  internal static string TryClaim(string table) => $"""
    INSERT INTO {table} (claim_key, claimed_by_event_id)
    VALUES (@key, @eventId)
    ON CONFLICT (claim_key) DO NOTHING
    """;

  /// <summary>The held subset of <c>@keys</c>, by primary key, ignoring expiry.</summary>
  internal static string FindClaimed(string table) => $"SELECT claim_key FROM {table} WHERE claim_key = ANY(@keys)";

  /// <summary>The holder of <c>@key</c>, or no row when nobody holds it.</summary>
  internal static string GetClaimedBy(string table) => $"SELECT claimed_by_event_id FROM {table} WHERE claim_key = @key";

  /// <summary>Releases <c>@key</c>.</summary>
  internal static string Release(string table) => $"DELETE FROM {table} WHERE claim_key = @key";

  /// <summary>
  /// Deletes the claims under the literal prefix <c>@prefix</c> taken before <c>@before</c>; <c>starts_with</c>
  /// rather than <c>LIKE</c>, so a <c>_</c> or <c>%</c> in the prefix cannot stretch the delete.
  /// </summary>
  internal static string Prune(string table) => $"DELETE FROM {table} WHERE starts_with(claim_key, @prefix) AND claimed_at < @before";

  /// <summary>
  /// Deletes up to <c>@max</c> claims that expired before <c>@before</c>, oldest expiry first, except under
  /// the literal prefixes in <c>@retained</c>.
  /// </summary>
  internal static string PruneExpired(string table) => $"""
    DELETE FROM {table} WHERE claim_key IN (
      SELECT c.claim_key FROM {table} c
      WHERE c.expires_at < @before
        AND NOT EXISTS (SELECT 1 FROM unnest(@retained) AS r(prefix) WHERE starts_with(c.claim_key, r.prefix))
      ORDER BY c.expires_at
      LIMIT @max)
    """;
}
