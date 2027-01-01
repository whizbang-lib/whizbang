// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// The one-time <c>[SoftDeleteMarker]</c> backfill (#3063) in a service whose models declare no marker, as no model of this
/// assembly does: it moves nothing and asks nothing of the database, so it needs no connection registered.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/PerspectiveLifeKeyMigration.cs</code-under-test>
public class SoftDeleteBackfillWithoutMarkersTests {
  [Test]
  public async Task TheBackfill_WithNoMarkerDeclared_MovesNothing_WithoutTheDatabaseAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();

    var moved = await PerspectiveSoftDeleteBackfill.RunAsync(services, CancellationToken.None);

    await Assert.That(PerspectiveSoftDeleteMarkers.All).IsEmpty().Because("no model of this assembly declares a marker");
    await Assert.That(moved).IsEqualTo(0L).Because("with no marker there is nothing to backfill, and no connection is asked for");
  }
}
