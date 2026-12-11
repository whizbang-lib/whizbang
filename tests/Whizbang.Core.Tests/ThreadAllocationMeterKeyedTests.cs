// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.Helpers;

namespace Whizbang.Core.Tests;

/// <summary>A test that shares a key with others does not run alone, and the meter's check says so.</summary>
/// <code-under-test>tests/Whizbang.Core.Tests/Helpers/ThreadAllocationMeter.cs</code-under-test>
[NotInParallel("ThreadAllocationMeterKeyed")]
public class ThreadAllocationMeterKeyedTests {
  [Test]
  public async Task ATestWithAKey_DoesNotRunAloneAsync() {
    await Assert.That(MeterRuntime.RunsAloneIn(TestContext.Current)).IsFalse();
  }
}
