// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The lock timeout that bounds making a table safe to squeeze (#3442): its default, its configuration key, its
/// validation, and that it reaches the coordinator.
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <code-under-test>src/Whizbang.Core/Workers/PgSqueezeTableRewriter.cs</code-under-test>
public class PgSqueezeTableRewriterTests {
  private const string KEY = "Whizbang:Workers:Maintenance:SqueezeLockTimeout";

  [Test]
  public async Task TheLockTimeout_DefaultsToTwoSeconds_AndBindsFromConfigurationAsync() {
    await Assert.That(new MaintenanceWorkerOptions().SqueezeLockTimeout).IsEqualTo(TimeSpan.FromSeconds(2));
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      [KEY] = "00:00:05",
    }).Build());
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();
    var coordinator = new RecordingCoordinator();

    var ratio = await provider.GetServices<ITableRewriter>().OfType<PgSqueezeTableRewriter>().Single()
      .RewriteAsync(coordinator, "wh_outbox", CancellationToken.None);

    await Assert.That(ratio).IsEqualTo(1.5);
    await Assert.That(coordinator.LockTimeouts).IsEqualTo(new SqueezeLockTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1)));
  }

  [Test]
  public async Task WithoutOptions_TheDefaultLockTimeoutsApplyAsync() {
    var coordinator = new RecordingCoordinator();

    _ = await new PgSqueezeTableRewriter().RewriteAsync(coordinator, "wh_outbox", CancellationToken.None);

    await Assert.That(coordinator.LockTimeouts).IsEqualTo(SqueezeLockTimeouts.Default);
  }

  [Test]
  [Arguments(1d, true)]
  [Arguments(0d, false)]
  [Arguments(-1d, false)]
  [Arguments(2147483648d, false)]
  public async Task TheLockTimeout_IsValidatedAsync(double milliseconds, bool valid) {
    var result = new MaintenanceWorkerOptionsValidator().Validate(
      null, new MaintenanceWorkerOptions { SqueezeLockTimeout = TimeSpan.FromMilliseconds(milliseconds) });

    await Assert.That(result.Succeeded).IsEqualTo(valid);
    if (!valid) {
      await Assert.That(result.FailureMessage).Contains(KEY);
    }
  }

  private sealed class RecordingCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public SqueezeLockTimeouts? LockTimeouts { get; private set; }

    public Task<double?> SqueezeTableAsync(string tableName, SqueezeLockTimeouts lockTimeouts, CancellationToken cancellationToken = default) {
      LockTimeouts = lockTimeouts;
      return Task.FromResult<double?>(1.5);
    }
  }
}
