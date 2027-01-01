// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// After a start, heavy steps wait a drawn number of passes before they run (#2914). A restart or an upgrade of a whole
/// fleet otherwise ran every database's catch-up work (rewrites, re-walks a migration sent back to the start) in its
/// first pass, at once on a shared server.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#heavy-work-after-a-start</docs>
[Category("Core")]
[Category("Workers")]
public class HeavyStepStartupDeferralTests {
  private sealed class HeavyStep(List<long> passes) : IHeavyMaintenanceStep {
    public string Name => "rewrite";
    public string HeavyWorkKind => "table-rewrite";
    public Task RunAsync(MaintenanceRunContext context) {
      passes.Add(context.Pass);
      return Task.CompletedTask;
    }
  }

  private sealed class LightStep(List<long> passes) : IMaintenanceStep {
    public string Name => "light";
    public Task RunAsync(MaintenanceRunContext context) {
      passes.Add(context.Pass);
      return Task.CompletedTask;
    }
  }

  private sealed class FixedDraw(double draw) : Random {
    public override double NextDouble() => draw;
  }

  private static MaintenanceWorker _worker(HeavyWorkOptions? options, double draw, params IMaintenanceStep[] steps) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(new NoOpWorkCoordinator());
    if (options is not null) {
      services.AddSingleton(Options.Create(options));
    }
    foreach (var step in steps) {
      services.AddSingleton(step);
    }
    return new MaintenanceWorker(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }),
      NullLogger<MaintenanceWorker>.Instance) { Random = new FixedDraw(draw) };
  }

  private static async Task _passesAsync(MaintenanceWorker worker, int count) {
    for (var i = 0; i < count; i++) {
      await worker.RunMaintenanceOnceAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task AHeavyStep_FirstRunsOnTheDrawnPass_AndEveryPassAfterAsync() {
    var heavy = new List<long>();
    var light = new List<long>();
    var worker = _worker(new HeavyWorkOptions { StartupDeferralPasses = 3 }, draw: 0.5, new HeavyStep(heavy), new LightStep(light));

    await _passesAsync(worker, 5);

    await Assert.That(heavy).IsEquivalentTo([3L, 4L, 5L], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a draw of a half over three passes puts the first heavy run on pass 3, after passes 1 and 2");
    await Assert.That(light).IsEquivalentTo([1L, 2L, 3L, 4L, 5L], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a step that is not heavy runs from the first pass, as before");
  }

  [Test]
  public async Task WithNoDeferral_AHeavyStepRunsFromTheFirstPassAsync() {
    var heavy = new List<long>();
    var worker = _worker(new HeavyWorkOptions { StartupDeferralPasses = 0 }, draw: 0.99, new HeavyStep(heavy));

    await _passesAsync(worker, 2);

    await Assert.That(heavy).IsEquivalentTo([1L, 2L], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task WithoutRegisteredOptions_TheDefaultDeferralAppliesAsync() {
    var heavy = new List<long>();
    var worker = _worker(options: null, draw: 0, new HeavyStep(heavy));

    await _passesAsync(worker, 2);

    await Assert.That(heavy).IsEquivalentTo([2L])
      .Because("turn-key: the default puts heavy steps off by at least one pass after a start");
  }

  [Test]
  public async Task TheDefault_IsUpToThreePasses_AndANegativeCountIsRefusedAsync() {
    await Assert.That(new HeavyWorkOptions().StartupDeferralPasses).IsEqualTo(3);
    var result = new HeavyWorkOptionsValidator().Validate(null, new HeavyWorkOptions { StartupDeferralPasses = -1 });
    await Assert.That(result.FailureMessage).Contains("Whizbang:HeavyWork:StartupDeferralPasses");
  }
}
