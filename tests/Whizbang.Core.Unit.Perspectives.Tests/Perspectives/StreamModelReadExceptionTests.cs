// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The transient error a fold on read throws (#2640), and the standard constructors every exception carries.</summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModelReadException.cs</code-under-test>
public class StreamModelReadExceptionTests {
  [Test]
  public async Task DefaultConstructor_SaysTheReadIsTransientAsync() {
    var thrown = new StreamModelReadException();

    await Assert.That(thrown.Message).Contains("transient");
    await Assert.That(thrown.ModelType).IsNull();
    await Assert.That(thrown.EventId).IsNull();
  }

  [Test]
  public async Task MessageConstructor_KeepsTheMessageAsync() {
    var thrown = new StreamModelReadException("read failed");

    await Assert.That(thrown.Message).IsEqualTo("read failed");
  }

  [Test]
  public async Task MessageAndInnerConstructor_KeepsBothAsync() {
    var cause = new InvalidOperationException("x");

    var thrown = new StreamModelReadException("read failed", cause);

    await Assert.That(thrown.Message).IsEqualTo("read failed");
    await Assert.That(thrown.InnerException).IsSameReferenceAs(cause);
  }

  [Test]
  public async Task ReadConstructor_WithNoModelType_ThrowsNamingTheParameterAsync() {
    var thrown = Assert.Throws<ArgumentNullException>(() => _ = new StreamModelReadException(null!, Guid.Empty, null, "reason"));

    await Assert.That(thrown.ParamName).IsEqualTo("modelType")
      .Because("the constructor refuses a missing model type itself, before the message names it");
  }
}
