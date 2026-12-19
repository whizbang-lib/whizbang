// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Generated;

namespace Whizbang.Sagas.Tests.Generated;

/// <summary>
/// The saga package's registration runs once per process, and only a registration that finished counts (#3220): a guard
/// claimed before the registration ran latched a failed first attempt, so every later call returned at once and the
/// process ran with the framework's saga messages unregistered.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Generated/InitializationGuard.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Generated/SagasJsonContextInitializer.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class InitializationGuardTests {
  [Test]
  public async Task AFirstRegistrationThatThrows_IsRunAgainByTheNextCall_ThenNeverAgainAsync() {
    var runs = 0;
    var guard = new InitializationGuard(() => {
      if (++runs == 1) {
        throw new InvalidOperationException("the first registration failed");
      }
    });

    await Assert.That(guard.Run).Throws<InvalidOperationException>()
      .Because("the failure reaches the caller, as it did before the guard");
    guard.Run();
    guard.Run();

    await Assert.That(runs).IsEqualTo(2)
      .Because("a failed registration must not latch the guard: the next call registers, and one that finished is final");
  }

  [Test]
  public async Task ARegistrationThatFinished_IsNotRunAgainAsync() {
    var runs = 0;
    var guard = new InitializationGuard(() => runs++);

    guard.Run();
    guard.Run();

    await Assert.That(runs).IsEqualTo(1);
  }

  [Test]
  public async Task ACallMadeFromInsideTheRegistration_DoesNotRunItAgainAsync() {
    var runs = 0;
    InitializationGuard? guard = null;
    guard = new InitializationGuard(() => {
      runs++;
      guard!.Run();
    });

    guard.Run();

    await Assert.That(runs).IsEqualTo(1)
      .Because("a registration that reaches its own initializer (through a registry callback) must not recurse");
  }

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
