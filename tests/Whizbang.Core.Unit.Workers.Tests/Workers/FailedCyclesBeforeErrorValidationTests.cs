// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Round 11 (#3068): the cycles in a row a maintenance task may fail before it is reported as an error. Three by default;
/// fewer than one would never report, so it is refused at start, naming its key.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorkerOptionsValidator.cs</code-under-test>
/// <docs>operations/infrastructure/maintenance#a-task-that-keeps-failing-is-reported</docs>
[Category("Workers")]
public class FailedCyclesBeforeErrorValidationTests {
  [Test]
  [Arguments(1, true)]
  [Arguments(3, true)]
  [Arguments(0, false)]
  [Arguments(-1, false)]
  public async Task TheFailedCyclesBeforeError_IsAtLeastOneAsync(int cycles, bool valid) {
    var result = new MaintenanceWorkerOptionsValidator().Validate(null, new MaintenanceWorkerOptions { FailedCyclesBeforeError = cycles });

    await Assert.That(result.Succeeded).IsEqualTo(valid);
    if (!valid) {
      await Assert.That(result.FailureMessage).Contains("Whizbang:Workers:Maintenance:FailedCyclesBeforeError");
    }
  }

  [Test]
  public async Task TheDefault_ReportsTheThirdFailureInARowAsync() =>
    await Assert.That(new MaintenanceWorkerOptions().FailedCyclesBeforeError).IsEqualTo(3);
}
