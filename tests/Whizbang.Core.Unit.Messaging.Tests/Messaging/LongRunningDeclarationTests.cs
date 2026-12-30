// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The long-running declaration a receptor carries (#3427, #3433): its execution mode is always stated, and the inline
/// mode always states a positive maximum duration, so "unbounded" cannot be written and the protection against a
/// handler that never returns is kept.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/LongRunningDeclaration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/LongRunningAttribute.cs</code-under-test>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
public class LongRunningDeclarationTests {
  [Test]
  public async Task Inline_StatesItsModeAndItsMaximumAsync() {
    var declaration = LongRunningDeclaration.Inline(TimeSpan.FromHours(2));

    await Assert.That(declaration.Execution).IsEqualTo(LongRunningExecution.Inline);
    await Assert.That(declaration.MaxDuration).IsEqualTo(TimeSpan.FromHours(2));
    await Assert.That(declaration).IsEqualTo(new LongRunningDeclaration(LongRunningExecution.Inline, TimeSpan.FromHours(2)))
      .Because("two declarations of the same mode and maximum are the same declaration");
  }

  [Test]
  [Arguments(0L)]
  [Arguments(-1L)]
  [Arguments(-10_000L)]
  public async Task AMaximumThatIsNotPositive_IsRefusedAsync(long ticks) {
    // -10,000 ticks is Timeout.InfiniteTimeSpan: "no maximum" is not expressible.
    await Assert.That(() => LongRunningDeclaration.Inline(TimeSpan.FromTicks(ticks)))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task AnExecutionModeThatDoesNotExist_IsRefusedAsync() {
    await Assert.That(() => new LongRunningDeclaration((LongRunningExecution)99, TimeSpan.FromMinutes(1)))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task TheAttribute_CarriesItsModeAndItsMaximumTextAsync() {
    var attribute = new LongRunningAttribute(LongRunningExecution.Inline) { MaxDuration = "02:00:00" };

    await Assert.That(attribute.Execution).IsEqualTo(LongRunningExecution.Inline);
    await Assert.That(attribute.MaxDuration).IsEqualTo("02:00:00");
    await Assert.That(new LongRunningAttribute(LongRunningExecution.Inline).MaxDuration).IsNull()
      .Because("the maximum is never defaulted; the build refuses an inline declaration without one");
  }
}
