// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3007: the inbox dispatch worker takes the claim options its fair share is configured by as a required dependency, so
/// a construction site cannot drop them and fall back to a default silently (WHIZ501); the registration supplies them.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
public class InboxDispatchWorkerConstructionTests {
  [Test]
  public async Task Constructor_WithoutClaimOptions_ThrowsAsync() {
    await Assert.That(() => new InboxDispatchUnitHarness(withoutClaimOptions: true)).Throws<ArgumentNullException>()
      .Because("the claim options are required: a missing registration fails loudly");
  }

  [Test]
  public async Task Constructor_WithClaimOptions_BuildsAsync() {
    await Assert.That(new InboxDispatchUnitHarness().Worker).IsNotNull();
  }
}
