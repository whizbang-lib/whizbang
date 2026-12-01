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
/// #2708: the maintenance step that records the positions of events archived to an object store before the archive kept
/// them reads a bounded number of objects per cycle, bound from <c>Whizbang:StreamIntegrity:ArchivedPositionIndex</c>; a
/// bound below its floor fails host start naming the key. A cycle reads batches until it caught up, walked its pass, or
/// spent <c>MaxCycleDuration</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/OriginPositions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamIntegrityOptionsValidator.cs</code-under-test>
public class ArchivedPositionIndexOptionsTests {
  [Test]
  public async Task ArchivedPositionIndex_ReadsTwentyObjectsPerCycle_ByDefaultAsync() {
    var index = new StreamIntegrityOptions().ArchivedPositionIndex;

    await Assert.That(index.BatchSize).IsEqualTo(20)
      .Because("each read of the archive is bounded, however many reads a cycle takes");
  }

  [Test]
  public async Task ArchivedPositionIndex_SpendsAtMostTenSecondsPerCycle_ByDefaultAsync() {
    var index = new StreamIntegrityOptions().ArchivedPositionIndex;

    await Assert.That(index.MaxCycleDuration).IsEqualTo(TimeSpan.FromSeconds(10))
      .Because("turnkey: a cycle keeps reading batches until it caught up or spent ten seconds (#2708)");
  }

  [Test]
  public async Task ArchivedPositionIndex_BindsFromItsSectionAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamIntegrity:ArchivedPositionIndex:BatchSize"] = "5",
      ["Whizbang:StreamIntegrity:ArchivedPositionIndex:MaxCycleDuration"] = "00:00:30",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var index = provider.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value.ArchivedPositionIndex;

    await Assert.That(index.BatchSize).IsEqualTo(5);
    await Assert.That(index.MaxCycleDuration).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task ArchivedPositionIndex_ABatchBelowOne_AndANonPositiveBudget_FailNamingTheKeysAsync() {
    var options = new StreamIntegrityOptions { ArchivedPositionIndex = { BatchSize = 0, MaxCycleDuration = TimeSpan.Zero } };
    var negative = new StreamIntegrityOptions { ArchivedPositionIndex = { MaxCycleDuration = TimeSpan.FromSeconds(-1) } };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);
    var negativeResult = new StreamIntegrityOptionsValidator().Validate(null, negative);

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:ArchivedPositionIndex:BatchSize");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:ArchivedPositionIndex:MaxCycleDuration");
    await Assert.That(negativeResult.Failed).IsTrue();
    await Assert.That(negativeResult.FailureMessage).Contains("Whizbang:StreamIntegrity:ArchivedPositionIndex:MaxCycleDuration");
  }
}
