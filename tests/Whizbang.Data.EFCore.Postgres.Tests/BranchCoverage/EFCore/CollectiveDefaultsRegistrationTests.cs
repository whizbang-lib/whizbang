// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.BranchCoverage.EFCore;

/// <summary>
/// Branch coverage for the collective apply policy <c>AddCollectiveEventsEFCore</c> registers: the
/// framework default when the host registered no <see cref="PostgresOptions"/>, and the host's
/// batching and statement timeout when it did.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/CollectiveEventsEFCoreExtensions.cs</code-under-test>
[Category("Shard5")]
public class CollectiveDefaultsRegistrationTests {

  [Test]
  public async Task CollectiveDefaults_TheBuiltInOnes_OrTheConsumersConfiguredOnesAsync() {
    var unconfigured = new ServiceCollection();
    unconfigured.AddCollectiveEventsEFCore<PolicyContext>();
    await using var unconfiguredProvider = unconfigured.BuildServiceProvider();

    var configured = new ServiceCollection();
    configured.Configure<CollectiveDefaults>(d => {
      d.BatchSize = 7;
      d.StatementTimeoutSeconds = 9;
      d.ReplaySpecCacheCapacity = 11;
    });
    configured.AddCollectiveEventsEFCore<PolicyContext>();
    await using var configuredProvider = configured.BuildServiceProvider();

    var fallback = unconfiguredProvider.GetRequiredService<CollectiveDefaults>();
    var custom = configuredProvider.GetRequiredService<CollectiveDefaults>();

    await Assert.That(fallback).IsEqualTo(CollectiveDefaults.BuiltIn());
    await Assert.That(custom.BatchSize).IsEqualTo(7);
    await Assert.That(custom.StatementTimeoutSeconds).IsEqualTo(9);
    await Assert.That(custom.ReplaySpecCacheCapacity).IsEqualTo(11);
  }

  [Test]
  public async Task TheCopiesReplaysShare_AreTheProcesss_NotAScopesAsync() {
    var services = new ServiceCollection();
    services.AddCollectiveEventsEFCore<PolicyContext>();
    await using var provider = services.BuildServiceProvider();
    await using var one = provider.CreateAsyncScope();
    await using var two = provider.CreateAsyncScope();

    await Assert.That(one.ServiceProvider.GetRequiredService<CollectiveReplayEvents>())
      .IsSameReferenceAs(two.ServiceProvider.GetRequiredService<CollectiveReplayEvents>());
  }

  // #3028 addendum A.3: the consumer's defaults never inherit; an incomplete one fails at its first use.
  [Test]
  public async Task CollectiveDefaults_ThatInherit_AreRefusedAsync() {
    var services = new ServiceCollection();
    services.Configure<CollectiveDefaults>(d => d.ArchivedRows = AbsentRowTreatment.Inherit);
    services.AddCollectiveEventsEFCore<PolicyContext>();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<CollectiveDefaults>).Throws<InvalidOperationException>();
  }

  /// <summary>A DbContext type argument; it is never constructed here.</summary>
  public sealed class PolicyContext(DbContextOptions<PolicyContext> options) : DbContext(options);
}
