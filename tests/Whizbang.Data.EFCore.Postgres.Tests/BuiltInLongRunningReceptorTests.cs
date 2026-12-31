// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The framework's own receptors that do long work inline are registered with a long-running declaration (#3427), at
/// every stage they are registered at, with a default maximum a host changes under <c>Whizbang:BuiltInReceptors</c>.
/// The ones whose work is bounded (budgeted, capped, or one statement) are registered without one and keep the default
/// renewal cap. This test fails when either list changes, so neither changes without a decision.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/OffloadedBodyKeyRewrapReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ScheduledPrefixTruncateReceptorRegistrar.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegritySweepScheduler.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/RebuildCommandReceptorRegistrar.cs</code-under-test>
/// <docs>fundamentals/receptors/long-running-receptors#the-frameworks-own-receptors</docs>
[Category("Shard1")]
public class BuiltInLongRunningReceptorTests {
  private static readonly LifecycleStage[] _defaultStages =
    [LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline, LifecycleStage.PostInboxInline];

  private sealed class Registry : IReceptorRegistry {
    public List<(Type Message, LifecycleStage Stage, LongRunningDeclaration? LongRunning)> Registered { get; } = [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      Registered.Add((typeof(TMessage), stage, null));
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage, LongRunningDeclaration longRunning) where TMessage : IMessage =>
      Registered.Add((typeof(TMessage), stage, longRunning));
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      Registered.Add((typeof(TMessage), stage, null));
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>Starts the built-in registrar named, over a host with the given options, and returns what it registered.</summary>
  private static async Task<Registry> _registerAsync(string builtIn, Action<BuiltInReceptorOptions>? configure = null) {
    var registry = new Registry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    // The rebuild command's registrar builds its receptor over the host's rebuild handling.
    services.AddSingleton(sp => new PerspectiveRebuildRequestHandler(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RebuildPerspectiveCommandReceptor>.Instance));
    if (configure is not null) {
      services.Configure(configure);
    }
    await using var sp = services.BuildServiceProvider();
    var scopes = sp.GetRequiredService<IServiceScopeFactory>();
    IHostedService registrar = builtIn switch {
      "rewrap" => new OffloadedBodyKeyRewrapReceptorRegistrar(sp, scopes, NullLogger<OffloadedBodyKeyRewrapReceptor>.Instance),
      "truncate" => new ScheduledPrefixTruncateReceptorRegistrar(sp, scopes, NullLogger<ScheduledPrefixTruncateReceptor>.Instance),
      "sweep" => new ScheduledIntegritySweepReceptorRegistrar(sp, scopes, NullLogger<ScheduledIntegritySweepReceptor>.Instance),
      "rebuild" => new RebuildCommandReceptorRegistrar(sp),
      "backfill" => new ArchiveReplicaBackfillReceptorRegistrar(sp, NullLogger<ArchiveReplicaBackfillReceptor>.Instance),
      "erasure" => new ScheduledSubjectErasureReceptorRegistrar(sp, scopes, NullLogger<ScheduledSubjectErasureReceptor>.Instance),
      _ => new RedeliveryRequestReceptorRegistrar(sp, scopes, NullLogger<RedeliveryRequestReceptor>.Instance,
        NullLogger<AuditRebuildRequestReceptor>.Instance, NullLogger<BackfillWindowAnswerReceptor>.Instance),
    };
    await registrar.StartAsync(CancellationToken.None);
    return registry;
  }

  private static (Type Message, LifecycleStage Stage, LongRunningDeclaration? LongRunning)[] _declaredAtEveryStage(Type message, TimeSpan maximum) =>
    [.. _defaultStages.Select(stage => (message, stage, (LongRunningDeclaration?)LongRunningDeclaration.Inline(maximum)))];

  [Test]
  public async Task TheOffloadedBodyKeyRewrap_IsDeclaredInline_ForADayByDefaultAsync() {
    var registry = await _registerAsync("rewrap");

    await Assert.That(registry.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(RewrapOffloadedBodyKeysCommand), TimeSpan.FromHours(24)));
  }

  [Test]
  public async Task TheScheduledPrefixTruncate_IsDeclaredInline_ForAnHourByDefaultAsync() {
    var registry = await _registerAsync("truncate");

    await Assert.That(registry.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(ScheduledPrefixTruncate), TimeSpan.FromHours(1)));
  }

  [Test]
  public async Task TheScheduledIntegritySweep_IsDeclaredInline_ForFourHoursByDefaultAsync() {
    var registry = await _registerAsync("sweep");

    await Assert.That(registry.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(ScheduledIntegritySweep), TimeSpan.FromHours(4)));
  }

  [Test]
  public async Task ThePerspectiveRebuildCommand_IsDeclaredInline_ForADayByDefaultAsync() {
    // With no background queue or multi-stream store the rebuild runs in the handler, over the whole store.
    var registry = await _registerAsync("rebuild");

    await Assert.That(registry.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(RebuildPerspectiveCommand), TimeSpan.FromHours(24)));
  }

  [Test]
  public async Task AHostsConfiguredMaximum_IsTheOneEachBuiltInDeclaresAsync() {
    var rewrap = await _registerAsync("rewrap", o => o.OffloadedBodyKeyRewrapMaxDuration = TimeSpan.FromHours(72));
    var truncate = await _registerAsync("truncate", o => o.ScheduledPrefixTruncateMaxDuration = TimeSpan.FromMinutes(20));
    var sweep = await _registerAsync("sweep", o => o.ScheduledIntegritySweepMaxDuration = TimeSpan.FromHours(10));
    var rebuild = await _registerAsync("rebuild", o => o.PerspectiveRebuildMaxDuration = TimeSpan.FromHours(36));

    await Assert.That(rewrap.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(RewrapOffloadedBodyKeysCommand), TimeSpan.FromHours(72)));
    await Assert.That(truncate.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(ScheduledPrefixTruncate), TimeSpan.FromMinutes(20)));
    await Assert.That(sweep.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(ScheduledIntegritySweep), TimeSpan.FromHours(10)));
    await Assert.That(rebuild.Registered).IsEquivalentTo(_declaredAtEveryStage(typeof(RebuildPerspectiveCommand), TimeSpan.FromHours(36)));
  }

  [Test]
  [Arguments("rewrap", "OffloadedBodyKeyRewrapMaxDuration")]
  [Arguments("truncate", "ScheduledPrefixTruncateMaxDuration")]
  [Arguments("sweep", "ScheduledIntegritySweepMaxDuration")]
  [Arguments("rebuild", "PerspectiveRebuildMaxDuration")]
  public async Task AConfiguredMaximumOfZero_StopsTheHostAtStartup_NamingItsKeyAsync(string builtIn, string key) {
    var refusal = await Assert.That(async () => await _registerAsync(builtIn, o => {
      o.OffloadedBodyKeyRewrapMaxDuration = TimeSpan.Zero;
      o.ScheduledPrefixTruncateMaxDuration = TimeSpan.Zero;
      o.ScheduledIntegritySweepMaxDuration = TimeSpan.Zero;
      o.PerspectiveRebuildMaxDuration = TimeSpan.Zero;
    })).Throws<InvalidOperationException>();

    await Assert.That(refusal!.Message).Contains("Whizbang:BuiltInReceptors:" + key);
  }

  [Test]
  [Arguments("backfill")]
  [Arguments("erasure")]
  [Arguments("redelivery")]
  public async Task ABuiltInWhoseWorkIsBounded_IsRegisteredWithoutADeclarationAsync(string builtIn) {
    // The replica backfill runs one budgeted repair, a scheduled erasure is one statement and one lookup, and the audit
    // rebuild request pages a capped selection: each fits the default renewal cap.
    var registry = await _registerAsync(builtIn);

    await Assert.That(registry.Registered).IsNotEmpty();
    await Assert.That(registry.Registered.Where(r => r.LongRunning is not null)).IsEmpty();
  }
}
