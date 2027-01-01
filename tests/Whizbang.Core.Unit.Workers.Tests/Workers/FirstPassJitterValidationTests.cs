// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The first pass's jitter (#2911) is a share of the interval: 0 runs the first pass at once, 1 waits up to a whole
/// interval, and anything else is refused at start, naming its key.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorkerOptionsValidator.cs</code-under-test>
/// <docs>fundamentals/workers/maintenance-steps#the-first-pass-after-a-start</docs>
[Category("Workers")]
public class FirstPassJitterValidationTests {
  [Test]
  [Arguments(0d, true)]
  [Arguments(0.5, true)]
  [Arguments(1d, true)]
  [Arguments(-0.01, false)]
  [Arguments(1.01, false)]
  [Arguments(double.NaN, false)]
  public async Task TheFirstPassJitter_IsAShareOfTheIntervalAsync(double jitter, bool valid) {
    var result = new MaintenanceWorkerOptionsValidator().Validate(null, new MaintenanceWorkerOptions { FirstPassJitter = jitter });

    await Assert.That(result.Succeeded).IsEqualTo(valid);
    if (!valid) {
      await Assert.That(result.FailureMessage).Contains("Whizbang:Workers:Maintenance:FirstPassJitter");
    }
  }

  [Test]
  public async Task TheDefault_WaitsUpToHalfTheIntervalAsync() =>
    await Assert.That(new MaintenanceWorkerOptions().FirstPassJitter).IsEqualTo(0.5);
}
