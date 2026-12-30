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

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3072: the maintenance step that finds and repairs digest buckets a restore before 1255 counted twice walks a bounded
/// slice of streams and repairs a bounded number of buckets per cycle, bound from
/// <c>Whizbang:StreamIntegrity:DoubledDigestBucketRepair</c>; a bound below one fails host start naming the key.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/DoubledDigestBucketRepairOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamIntegrityOptionsValidator.cs</code-under-test>
public class DoubledDigestBucketRepairOptionsTests {
  [Test]
  public async Task DoubledDigestBucketRepair_WalksTwoThousandStreams_AndRepairsAHundredBucketsPerCycle_ByDefaultAsync() {
    var repair = new StreamIntegrityOptions().DoubledDigestBucketRepair;

    await Assert.That(repair.ScanStreamsPerCycle).IsEqualTo(2000)
      .Because("the walk that finds the damage reads a bounded slice of streams per cycle");
    await Assert.That(repair.MaxRepairsPerCycle).IsEqualTo(100)
      .Because("turnkey: the repair rewrites at most a hundred buckets per cycle, so a large backlog drains over cycles");
    await Assert.That(repair.GroupsPerCycle).IsEqualTo(4)
      .Because("#3074: each group's give-back and rebuild reads the group's buckets and events, so a cycle takes a few");
    await Assert.That(repair.RemovedRowCheckRowsPerCycle).IsEqualTo(10_000)
      .Because("#3237: the walk that checks every group once is paced by the removed rows it reads, so a large store is walked in days, not weeks");
    await Assert.That(repair.RemovedRowCheckMaxDuration).IsEqualTo(TimeSpan.FromSeconds(10))
      .Because("#3312: a pass of that walk stops well inside the default command timeout of 30 seconds, whatever its groups cost");
  }

  [Test]
  public async Task DoubledDigestBucketRepair_BindsFromItsSectionAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamIntegrity:DoubledDigestBucketRepair:ScanStreamsPerCycle"] = "50",
      ["Whizbang:StreamIntegrity:DoubledDigestBucketRepair:MaxRepairsPerCycle"] = "7",
      ["Whizbang:StreamIntegrity:DoubledDigestBucketRepair:GroupsPerCycle"] = "3",
      ["Whizbang:StreamIntegrity:DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle"] = "250",
      ["Whizbang:StreamIntegrity:DoubledDigestBucketRepair:RemovedRowCheckMaxDuration"] = "00:00:03",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var repair = provider.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value.DoubledDigestBucketRepair;

    await Assert.That(repair.ScanStreamsPerCycle).IsEqualTo(50);
    await Assert.That(repair.MaxRepairsPerCycle).IsEqualTo(7);
    await Assert.That(repair.GroupsPerCycle).IsEqualTo(3);
    await Assert.That(repair.RemovedRowCheckRowsPerCycle).IsEqualTo(250);
    await Assert.That(repair.RemovedRowCheckMaxDuration).IsEqualTo(TimeSpan.FromSeconds(3));
  }

  [Test]
  public async Task DoubledDigestBucketRepair_BoundsBelowOne_FailNamingTheKeysAsync() {
    var options = new StreamIntegrityOptions {
      DoubledDigestBucketRepair = {
        ScanStreamsPerCycle = 0, MaxRepairsPerCycle = 0, GroupsPerCycle = 0, RemovedRowCheckRowsPerCycle = 0,
        RemovedRowCheckMaxDuration = TimeSpan.Zero,
      },
    };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:DoubledDigestBucketRepair:ScanStreamsPerCycle");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:DoubledDigestBucketRepair:MaxRepairsPerCycle");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:DoubledDigestBucketRepair:GroupsPerCycle");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:DoubledDigestBucketRepair:RemovedRowCheckMaxDuration");
  }
}
