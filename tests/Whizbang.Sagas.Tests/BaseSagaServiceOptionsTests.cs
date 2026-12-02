// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A hand-written saga service is built from the host's <see cref="SagaOptions"/>: the only constructor takes them, and
/// a null is refused rather than quietly replaced by default settings of the service's own (#2737).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class BaseSagaServiceOptionsTests {

  /// <summary>A hand-written service given no options throws, naming them, instead of running on defaults.</summary>
  [Test]
  public async Task HandWrittenService_WithoutOptions_ThrowsAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero))));

    var thrown = await Assert.That(() => new ClosingSagaService("NoOptions", emitter, itemRepository: null, projection: null, options: null!, logger: null))
      .ThrowsExactly<ArgumentNullException>();

    await Assert.That(thrown!.ParamName).IsEqualTo("options");
  }
}
