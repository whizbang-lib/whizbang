// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Startup;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// #3028 (owner decision 2026-12-15): the <c>CollectiveModels</c> startup step registers, when a host starts, each model
/// its <c>[CollectiveApplyFor]</c> handlers name, from the generated collective registry, before any apply of it. The
/// harness starts as a host does, so it runs the step when it is created.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveModelRegistrationStartupStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class CollectiveModelRegistrationStartupStepTests {
  private const string MODELS =
    "SELECT string_agg(model_name || '=' || model_key || ':' || (retired_at IS NULL)::text, ',' ORDER BY model_name) "
    + "FROM wh_collective_models WHERE model_name IN (@a, @l)";

  [Test]
  public async Task AtHostStart_EachModelAHandlerNames_IsRegistered_BeforeItsFirstApplyAsync() {
    await using var h = await CollectiveHarness.CreateAsync();

    var models = await h.ScalarAsync<string>(MODELS, ("a", _name<StampAccount>()), ("l", _name<StampLedger>()));

    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_collective_apply_progress")).IsEqualTo(0L)
      .Because("the premise: nothing has applied, so only the start can have registered them");
    await Assert.That(models).Matches($"^{_pattern<StampAccount>()}=\\d+:true,{_pattern<StampLedger>()}=\\d+:true$");
  }

  [Test]
  public async Task ARestart_RegistersNothingNew_AndKeepsEveryKeyAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var before = await h.ScalarAsync<string>(MODELS, ("a", _name<StampAccount>()), ("l", _name<StampLedger>()));

    var report = await new CollectiveModelRegistrationStartupStep(h.Services).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(report.Reason).Contains("0 registered, 0 retired");
    await Assert.That(await h.ScalarAsync<string>(MODELS, ("a", _name<StampAccount>()), ("l", _name<StampLedger>())))
      .IsEqualTo(before).Because("registration is idempotent: a restart keeps each model's key");
  }

  [Test]
  public async Task AnAccountEvicted_BeforeAnyApply_RecordsItsAbsenceAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);

    await h.EvictAsync(a);

    await Assert.That(await h.ScalarAsync<long>(
        "SELECT count(*) FROM wh_collective_absences WHERE row_id = @r AND kind = 4 AND model_name = @m",
        ("r", a), ("m", _name<StampAccount>())))
      .IsEqualTo(1L).Because("the model was registered at start, so its first eviction records the absence");
  }

  [Test]
  public async Task AHostThatFoldsTheModels_WithEveryHandlerRemoved_RetiresThem_AndKeepsTheirKeysAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var before = await h.ScalarAsync<string>(MODELS, ("a", _name<StampAccount>()), ("l", _name<StampLedger>()));
    // The next release: the same perspectives, no collective handler.
    var services = new ServiceCollection();
    services.AddSingleton(h.Services.GetRequiredService<Whizbang.Data.Postgres.PostgresArchiveConnection>());
    services.AddSingleton(h.Services.GetRequiredService<Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry>());
    await using var release = services.BuildServiceProvider();

    var report = await new CollectiveModelRegistrationStartupStep(release).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Reason).StartsWith("0 collective model(s) declared: 0 registered,");
    await Assert.That(await h.ScalarAsync<string>(MODELS, ("a", _name<StampAccount>()), ("l", _name<StampLedger>())))
      .IsEqualTo(before!.Replace(":true", ":false", StringComparison.Ordinal))
      .Because("both are folded here and no handler names them: retired, each keeping its key");
  }

  [Test]
  public async Task AHostWithNoCollectivesAndNoPerspectives_ReachesNoDatabaseAsync() {
    // No connection is registered: reaching the database would throw.
    await using var services = new ServiceCollection().BuildServiceProvider();
    var step = new CollectiveModelRegistrationStartupStep(services);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(step.Descriptor.Name).IsEqualTo(CollectiveModelRegistrationStartupStep.STEP_NAME);
    await Assert.That(step.Descriptor.Blocking).IsTrue().Because("no eviction may run before the models are registered");
    await Assert.That(step.Descriptor.DependsOn).Contains(FrameworkStartupSteps.MIGRATE);
  }

  private static string _name<T>() => TypeNameFormatter.FormatClrTypeName(typeof(T));

  private static string _pattern<T>() => System.Text.RegularExpressions.Regex.Escape(_name<T>());
}
