// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Generated;

namespace Whizbang.Sagas.Component.Tests;

/// <summary>
/// The saga package's registration runs once per process when many threads call it at once (#3220). The single-threaded
/// behavior is covered in <c>Whizbang.Sagas.Tests</c>; this one runs callers on the thread pool, so it is a component test.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Generated/InitializationGuard.cs</code-under-test>
[Category("Component")]
[Category("Saga")]
public class InitializationGuardConcurrencyTests {
  [Test]
  public async Task CallsOnManyThreads_RunTheRegistrationOnceAsync() {
    var runs = 0;
    using var release = new ManualResetEventSlim();
    var guard = new InitializationGuard(() => {
      Interlocked.Increment(ref runs);
      release.Wait();
    });

    var callers = Enumerable.Range(0, 8).Select(_ => Task.Run(guard.Run)).ToArray();
    release.Set();
    await Task.WhenAll(callers);

    await Assert.That(runs).IsEqualTo(1);
  }
}
