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
/// #3184: identifying legacy composite children is bound from <c>Whizbang:StreamIntegrity:LegacyCompositeChildren</c> with
/// documented defaults, and a bound outside its range fails host start naming the key. The report sums a state over its
/// groups, and the cleanup is report-only unless asked to apply.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/LegacyCompositeChildren.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamIntegrityOptionsValidator.cs</code-under-test>
public class LegacyCompositeChildOptionsTests {
  private const string SECTION = "Whizbang:StreamIntegrity:LegacyCompositeChildren:";

  [Test]
  public async Task LegacyCompositeChildren_HaveTheDocumentedDefaultsAsync() {
    var options = new StreamIntegrityOptions().LegacyCompositeChildren;

    await Assert.That(options.MaxRowsRead).IsEqualTo(10_000);
    await Assert.That(options.SampleSize).IsEqualTo(5);
  }

  [Test]
  public async Task LegacyCompositeChildren_BindFromTheirSectionAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      [SECTION + "MaxRowsRead"] = "250",
      [SECTION + "SampleSize"] = "0",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value.LegacyCompositeChildren;

    await Assert.That(options.MaxRowsRead).IsEqualTo(250);
    await Assert.That(options.SampleSize).IsEqualTo(0);
  }

  [Test]
  [Arguments(0, 5, "MaxRowsRead")]
  [Arguments(1, -1, "SampleSize")]
  [Arguments(1, LegacyCompositeChildOptions.MAX_SAMPLE_SIZE + 1, "SampleSize")]
  public async Task LegacyCompositeChildren_ABoundOutsideItsRange_FailsNamingTheKeyAsync(int maxRowsRead, int sampleSize, string key) {
    var options = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = maxRowsRead, SampleSize = sampleSize } };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains(SECTION + key);
  }

  [Test]
  [Arguments(0)]
  [Arguments(LegacyCompositeChildOptions.MAX_SAMPLE_SIZE)]
  public async Task LegacyCompositeChildren_AtTheirBounds_AreValidAsync(int sampleSize) {
    var options = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 1, SampleSize = sampleSize } };

    var result = new StreamIntegrityOptionsValidator().Validate(null, options);

    await Assert.That(result.Failed).IsFalse();
  }

  [Test]
  public async Task Report_CountOf_SumsOneStateOverEveryGroupAsync() {
    var origin = Guid.CreateVersion7(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var report = new LegacyCompositeChildReport {
      Counts = [
        new(origin, "t1", "A", LegacyCompositeChildState.Waiting, 3, []),
        new(origin, "t2", "A", LegacyCompositeChildState.Waiting, 4, []),
        new(origin, "t1", "A", LegacyCompositeChildState.Placed, 9, []),
      ],
    };

    await Assert.That(report.CountOf(LegacyCompositeChildState.Waiting)).IsEqualTo(7L);
    await Assert.That(report.CountOf(LegacyCompositeChildState.Placed)).IsEqualTo(9L);
    await Assert.That(report.CountOf(LegacyCompositeChildState.EligibleDuplicate)).IsEqualTo(0L);
  }

  [Test]
  public async Task CleanupRequest_IsReportOnlyByDefault_WithTheDocumentedReasonAsync() {
    var request = new LegacyDuplicateCleanupRequest { RequestedBy = "operator-a" };

    await Assert.That(request.Apply).IsFalse().Because("the cleanup changes nothing unless asked to apply");
    await Assert.That(request.Reason).IsEqualTo(LegacyDuplicateCleanupRequest.DEFAULT_REASON);
    await Assert.That(request.OriginServiceId).IsNull();
  }

  [Test]
  public async Task LegacyDuplicates_IsAKindOfItsOwn_OutsideAllAsync() {
    await Assert.That(IntegrityUnresolvedKinds.All.HasFlag(IntegrityUnresolvedKinds.LegacyDuplicates)).IsFalse()
      .Because("All keeps its value, so a selection an earlier release made picks as it did; the held rows it names already "
               + "include every legacy duplicate");
  }
}
