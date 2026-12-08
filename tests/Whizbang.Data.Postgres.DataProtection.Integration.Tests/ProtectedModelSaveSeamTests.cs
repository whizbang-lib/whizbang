// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// The guard on the runner's key seam (#2918): every runner entry point that saves a protected model (a run, a rewind
/// that replays and snapshots, a rewind from a snapshot, a snapshot bootstrap, a rebuild that starts from the newest
/// snapshot) is driven by a service instance that has
/// cached nothing, and none may fetch a key on a thread. A save site that serializes a model the seam has not seen, or a
/// read that deserializes one before its keys are cached, makes the leases count a blocking fetch, and this fails.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedDocuments.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class ProtectedModelSaveSeamTests {
  [Test]
  [Timeout(180_000)]
  public async Task EveryRunnerEntryPointThatSaves_OnAnInstanceThatCachedNothing_NeverWaitsForAKeyAsync(CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var instance = ProtectedDrainWorkers.Instance;
    var name = ProtectedDrainDatabases.PerspectiveName;
    var enrollment = (Guid)TrackedGuid.New();
    await using var conn = new NpgsqlConnection(databases.ConnectionString);
    await conn.OpenAsync(cancellationToken);
    var writer = await databases.ServicesAsync();
    var opened = await ProtectedDrainDatabases.CommitAsync(writer, conn, instance, enrollment,
      new EnrollmentOpened { EnrollmentId = enrollment, Email = "seam@example.com", Score = 1, Region = "US" }, cancellationToken);
    var restated = await ProtectedDrainDatabases.CommitAsync(writer, conn, instance, enrollment,
      new EnrollmentRestated { EnrollmentId = enrollment, Email = "seam@example.com", Score = 2, Region = "EU" }, cancellationToken);

    var run = await _waitsOfAsync(databases, (runner, ct) => runner.RunAsync(enrollment, name, null, ct), cancellationToken);
    var rewind = await _waitsOfAsync(databases, (runner, ct) => runner.RewindAndRunAsync(enrollment, name, opened, ct), cancellationToken);
    var fromSnapshot = await _waitsOfAsync(databases, (runner, ct) => runner.RewindAndRunAsync(enrollment, name, restated, ct), cancellationToken);
    var bootstrap = await _waitsOfAsync(databases, (runner, ct) => runner.BootstrapSnapshotAsync(enrollment, name, restated, ct), cancellationToken);
    var rebuildFromSnapshot = await _waitsOfAsync(databases, (runner, ct) => runner.RunRebuildFromLatestSnapshotAsync(enrollment, name, ct), cancellationToken);
    var row = await databases.TextOfAsync(await databases.TableAsync(), cancellationToken);
    var snapshots = await databases.TextOfAsync("wh_perspective_snapshots", cancellationToken);

    await Assert.That(run).IsEqualTo(0).Because("a run folds and saves the model");
    await Assert.That(rewind).IsEqualTo(0).Because("a rewind replays, snapshots every event and saves");
    await Assert.That(fromSnapshot).IsEqualTo(0).Because("a rewind above a snapshot reads it, then folds and saves");
    await Assert.That(bootstrap).IsEqualTo(0).Because("a bootstrap reads the row and snapshots it");
    await Assert.That(rebuildFromSnapshot).IsEqualTo(0)
      .Because("a rebuild from the newest snapshot reads it before anything else, then folds and saves");
    await Assert.That(row).DoesNotContain("seam@example.com").And.Contains("\"ct\"");
    await Assert.That(snapshots).IsNotEmpty().And.DoesNotContain("seam@example.com");
  }

  // The blocking fetches one entry point makes, driven by a service instance of its own that has cached no key.
  private static async Task<long> _waitsOfAsync(
      ProtectedDrainDatabases databases, Func<IPerspectiveRunner, CancellationToken, Task> drive, CancellationToken ct) {
    var services = await databases.ServicesAsync();
    var leases = services.GetRequiredService<ProtectedPayloadLeases>();
    await using var scope = services.CreateAsyncScope();
    var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>()
      .GetRunner(ProtectedDrainDatabases.PerspectiveName, scope.ServiceProvider)!;
    await drive(runner, ct);
    return leases.BlockingFetches;
  }
}
