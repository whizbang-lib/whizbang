// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Whizbang.Sagas.Generated;

/// <summary>
/// Runs a module's registration once per process for <see cref="SagasJsonContextInitializer"/>, which both the module
/// initializer and every turnkey consumer call. Only a registration that finished counts (#3220): one that throws leaves the
/// guard open, so the next call registers again instead of returning at once over a process with nothing registered.
/// </summary>
/// <remarks>
/// Callers on other threads wait for a registration in progress and then see it finished. A call made from inside the
/// registration itself (through a registry callback) returns without running it again.
/// </remarks>
/// <param name="initialize">The registration to run. Its steps must be safe to run again after a failure part way.</param>
/// <tests>tests/Whizbang.Sagas.Tests/Generated/InitializationGuardTests.cs</tests>
internal sealed class InitializationGuard(Action initialize) {
  private readonly Lock _gate = new();
  private bool _initialized;
  private bool _running;

  /// <summary>Runs the registration unless one has finished.</summary>
  /// <remarks>Always under the lock: it is called at module load and by each turnkey consumer, never on a hot path.</remarks>
  public void Run() {
    lock (_gate) {
      if (_initialized || _running) {
        return;
      }
      _running = true;
      try {
        initialize();
        _initialized = true;
      } finally {
        _running = false;
      }
    }
  }
}
