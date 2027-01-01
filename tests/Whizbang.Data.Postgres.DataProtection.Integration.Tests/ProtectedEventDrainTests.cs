// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// The live perspective worker drain of a protected event (#2918): the event is stored sealed, the claim loop hands its
/// stream to the drain, which reads it, applies it and saves the model sealed, and a lens reads the model back in
/// plaintext, with no key fetched on a thread anywhere (the leases' blocking-fetch seam counts every one). The drain
/// resolves the keys of the subjects a batch's protected events name in one call before it applies the batch, and the
/// runner's key seam resolves the model's own keys; an event that names no subject leaves the model to that seam alone.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class ProtectedEventDrainTests {
  private const string EMAIL = "drain@example.com";

  [Test]
  [Timeout(180_000)]
  public async Task TheLiveDrain_OfAProtectedEvent_StoresEventAndModelSealed_AndNeverWaitsForAKeyAsync(CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var services = await databases.ServicesAsync();
    await using var workers = ProtectedDrainWorkers.Create(services);
    await using var conn = new NpgsqlConnection(databases.ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await ProtectedDrainDatabases.RegisterAsync(conn, ProtectedDrainWorkers.Instance, cancellationToken);
    await workers.StartAsync(cancellationToken);
    var leases = services.GetRequiredService<ProtectedPayloadLeases>();
    var enrollment = (Guid)TrackedGuid.New();

    var applied = workers.Applied.WaitAsync(streams => streams.Contains(enrollment), cancellationToken);
    await ProtectedDrainDatabases.CommitAsync(services, conn, ProtectedDrainWorkers.Instance, enrollment,
      new EnrollmentOpened { EnrollmentId = enrollment, Email = EMAIL, Score = 7, Region = "US" }, cancellationToken);
    await applied;
    var fetchesOfTheDrain = leases.BlockingFetches;

    var table = await databases.TableAsync();
    var events = await databases.TextOfAsync("wh_event_store", cancellationToken);
    var row = await databases.TextOfAsync(table, cancellationToken);
    await using var scope = services.CreateAsyncScope();
    var read = await new EFCorePostgresLensQuery<EnrollmentModel>(
      scope.ServiceProvider.GetRequiredService<ProtectedDrainDbContext>(), table,
      services.GetRequiredService<IScopeContextAccessor>(), Options.Create(new WhizbangCoreOptions { DefaultQueryScope = QueryScope.Global }))
      .GetByIdAsync(enrollment, cancellationToken);

    await Assert.That(events).DoesNotContain(EMAIL).Because("the event is protected, so the event store holds it sealed");
    await Assert.That(row).DoesNotContain(EMAIL).And.Contains("\"ct\"");
    await Assert.That(read!.Email).IsEqualTo(EMAIL);
    await Assert.That(read.Score).IsEqualTo(7);
    await Assert.That(fetchesOfTheDrain).IsEqualTo(0)
      .Because("the drain resolves the batch's keys, and the runner the model's, before anything reads or writes sealed");
    await Assert.That(leases.BlockingFetches).IsEqualTo(0).Because("the lens resolves its rows' keys before it materializes them");
  }

  [Test]
  [Timeout(180_000)]
  public async Task TheLiveDrain_OfAnEventNamingNoSubject_SavesTheModelSealed_AndNeverWaitsForAKeyAsync(CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var services = await databases.ServicesAsync();
    await using var workers = ProtectedDrainWorkers.Create(services);
    await using var conn = new NpgsqlConnection(databases.ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await ProtectedDrainDatabases.RegisterAsync(conn, ProtectedDrainWorkers.Instance, cancellationToken);
    await workers.StartAsync(cancellationToken);
    var leases = services.GetRequiredService<ProtectedPayloadLeases>();
    var enrollment = (Guid)TrackedGuid.New();

    var applied = workers.Applied.WaitAsync(streams => streams.Contains(enrollment), cancellationToken);
    await ProtectedDrainDatabases.CommitAsync(services, conn, ProtectedDrainWorkers.Instance, enrollment,
      new EnrollmentRestated { EnrollmentId = enrollment, Email = EMAIL, Score = 9, Region = "EU" }, cancellationToken);
    await applied;

    var row = await databases.TextOfAsync(await databases.TableAsync(), cancellationToken);

    await Assert.That(row).DoesNotContain(EMAIL).And.Contains("\"ct\"");
    await Assert.That(leases.BlockingFetches).IsEqualTo(0)
      .Because("the batch's events name no subject, so the runner's key seam resolves the folded model's keys");
  }
}
