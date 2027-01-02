// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// #3007: <see cref="ClaimWorkerOptions.MinimumWorkShare"/> is checked where the options are read, naming its key. A share
/// of zero or less guarantees neither class anything, which is the starvation it exists to stop; above a half, the two
/// classes' guarantees together exceed the bound.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorkerOptionsValidator.cs</code-under-test>
public class ClaimWorkerOptionsValidatorTests {
  [Test]
  public async Task Validate_TheDefaults_SucceedAsync() {
    var result = new ClaimWorkerOptionsValidator().Validate(null, new ClaimWorkerOptions());

    await Assert.That(result.Succeeded).IsTrue();
    await Assert.That(new ClaimWorkerOptions().MinimumWorkShare).IsEqualTo(0.25);
  }

  [Test]
  [Arguments(0.01)]
  [Arguments(0.5)]
  public async Task Validate_AShareAboveZeroAndAtMostAHalf_SucceedsAsync(double share) {
    var result = new ClaimWorkerOptionsValidator().Validate(null, new ClaimWorkerOptions { MinimumWorkShare = share });

    await Assert.That(result.Succeeded).IsTrue();
  }

  [Test]
  [Arguments(0.0)]
  [Arguments(-0.25)]
  [Arguments(0.51)]
  [Arguments(double.NaN)]
  public async Task Validate_AShareOutsideItsRange_FailsNamingTheKeyAsync(double share) {
    var result = new ClaimWorkerOptionsValidator().Validate(null, new ClaimWorkerOptions { MinimumWorkShare = share });

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:Workers:Claim:MinimumWorkShare");
  }

  [Test]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task Validate_AnInFlightDrainMaxAgeBelowOneSecond_FailsNamingTheKeyAsync(int seconds) {
    var result = new ClaimWorkerOptionsValidator().Validate(null, new ClaimWorkerOptions { InFlightDrainMaxAgeSeconds = seconds });

    await Assert.That(result.Failed).IsTrue()
      .Because("an age of zero or less would hold no stream out of the re-offer, or fall back silently (#3218)");
    await Assert.That(result.FailureMessage).Contains("Whizbang:Workers:Claim:InFlightDrainMaxAgeSeconds");
  }

  [Test]
  public async Task Validate_AnInFlightDrainMaxAgeOfOneSecond_SucceedsAsync() {
    var result = new ClaimWorkerOptionsValidator().Validate(null, new ClaimWorkerOptions { InFlightDrainMaxAgeSeconds = 1 });

    await Assert.That(result.Succeeded).IsTrue();
  }

  [Test]
  [Arguments(249)]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task Validate_AClaimIntervalBelowItsMinimum_FailsNamingTheKeyAsync(int milliseconds) {
    var result = new ClaimWorkerOptionsValidator().Validate(
      null, new ClaimWorkerOptions { NotifyHealthyPollingIntervalMilliseconds = milliseconds });

    await Assert.That(result.Failed).IsTrue()
      .Because("every instance claims this often for as long as it runs; zero or less is no interval (#3495)");
    await Assert.That(result.FailureMessage).Contains("Whizbang:Workers:Claim:NotifyHealthyPollingIntervalMilliseconds").And.Contains("250");
  }

  [Test]
  [Arguments(250)]
  [Arguments(null)]
  public async Task Validate_AClaimIntervalAtItsMinimum_OrNone_SucceedsAsync(int? milliseconds) {
    var result = new ClaimWorkerOptionsValidator().Validate(
      null, new ClaimWorkerOptions { NotifyHealthyPollingIntervalMilliseconds = milliseconds });

    await Assert.That(result.Succeeded).IsTrue();
  }

  [Test]
  public async Task Validate_AStallWarningBelowOneSecond_FailsNamingTheKeyAsync() {
    var result = new ClaimWorkerOptionsValidator().Validate(null, new ClaimWorkerOptions { RepeatStallWarningSeconds = 0 });

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:Workers:Claim:RepeatStallWarningSeconds");
  }

  [Test]
  public async Task Validate_BothSettingsOutOfRange_NamesBothKeysAsync() {
    var result = new ClaimWorkerOptionsValidator().Validate(
      null, new ClaimWorkerOptions { MinimumWorkShare = 0.9, InFlightDrainMaxAgeSeconds = 0 });

    await Assert.That(result.FailureMessage).Contains("Whizbang:Workers:Claim:MinimumWorkShare")
      .And.Contains("Whizbang:Workers:Claim:InFlightDrainMaxAgeSeconds");
  }

  [Test]
  public async Task Validate_ANullOptionsInstance_ThrowsAsync() =>
    await Assert.That(() => new ClaimWorkerOptionsValidator().Validate(null, null!)).Throws<ArgumentNullException>();

  [Test]
  public async Task TheTurnkeyPipeline_RejectsAShareOutsideItsRangeAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Workers:Claim:MinimumWorkShare"] = "0.9",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(() => provider.GetRequiredService<IOptions<ClaimWorkerOptions>>().Value)
      .Throws<OptionsValidationException>()
      .Because("the validator is registered by the pipeline and the key is bound, so a bad share fails where it is read");
  }
}
