// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Whizbang.Sagas.Generated;

/// <summary>
/// Runs a module's registration once per process for <see cref="SagasJsonContextInitializer"/>, which both the module
/// initializer and every turnkey consumer call.
/// </summary>
/// <param name="initialize">The registration to run.</param>
/// <tests>tests/Whizbang.Sagas.Tests/Generated/InitializationGuardTests.cs</tests>
internal sealed class InitializationGuard(Action initialize) {
  private int _initialized;

  /// <summary>Runs the registration unless it has run.</summary>
  public void Run() {
    if (Interlocked.Exchange(ref _initialized, 1) != 0) {
      return;
    }
    initialize();
  }
}
