// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Coverage for <see cref="PgSearchPath.Apply"/>'s second no-op branch — a connection string that
/// already carries an explicit <c>Search Path</c>. No existing test exercises this branch (only the
/// null/blank-<c>searchPath</c> no-op and the apply-a-search-path branches are covered elsewhere).
/// Pure string manipulation — no database is used in this file.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgSearchPath.cs</code-under-test>
[Category("Shard1")]
public class PgSearchPathCoverageTests {

  // Operator config must win: if a connection string already pins a search path (an explicit
  // deployment choice) and this silently overwrote it with the resolver's guess, raw notification
  // components (signal transport, durable-signal tail, schedule claimer, poll sources) would query
  // against the wrong schema on a multi-schema deployment — resolving unqualified tables against
  // whatever schema the overwrite picked instead of the one the operator configured.
  [Test]
  public async Task Apply_ConnectionStringAlreadyHasSearchPath_ReturnsItUnchangedAsync() {
    const string original = "Host=coverage-host;Database=coverage_db;Search Path=already_set";

    var result = PgSearchPath.Apply(original, "different_schema");

    await Assert.That(result).IsEqualTo(original)
      .Because("an explicit Search Path already in the connection string is an operator choice — "
             + "it must win over the resolver's search path, not be silently overwritten");
  }
  // Hotfix: public is the server's default schema, so a public-schema service sends no search_path startup parameter.
  // Azure's built-in PgBouncer (transaction mode) refuses any startup parameter it neither ignores nor tracks with
  // FATAL 08P01 "unsupported startup parameter: search_path", which crash-looped every pod at startup.
  [Test]
  [Arguments("public")]
  [Arguments("\"public\"")]
  [Arguments(" public ")]
  public async Task Apply_ThePublicSchema_AddsNoSearchPathAsync(string schema) {
    const string original = "Host=coverage-host;Database=coverage_db";

    var result = PgSearchPath.Apply(original, schema);

    await Assert.That(new Npgsql.NpgsqlConnectionStringBuilder(result).SearchPath).IsNull()
      .Because("public needs no search path, and a pooler that does not track search_path refuses the startup parameter");
  }

  // A named schema still needs its search path: the raw components address unqualified tables in it.
  [Test]
  public async Task Apply_ANamedSchema_StillAddsItsSearchPathAsync() {
    var result = PgSearchPath.Apply("Host=coverage-host;Database=coverage_db", "svc_schema");

    await Assert.That(new Npgsql.NpgsqlConnectionStringBuilder(result).SearchPath).IsEqualTo("svc_schema");
  }

  // The rule is one predicate, shared by the lanes and the raw components.
  [Test]
  [Arguments(null, false)]
  [Arguments("", false)]
  [Arguments("  ", false)]
  [Arguments("public", false)]
  [Arguments("\"public\"", false)]
  [Arguments("svc", true)]
  [Arguments("svc, public", true)]
  public async Task NeedsStartupParameter_IsTrueOnlyForANamedSchemaAsync(string? searchPath, bool expected) {
    await Assert.That(PgSearchPath.NeedsStartupParameter(searchPath)).IsEqualTo(expected);
  }
}
