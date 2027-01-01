// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Transports.AzureServiceBus.Integration.Tests.Containers;

/// <summary>
/// Runs before every test of the assembly, so no test class has to remember it: once the emulator refuses everything, each
/// test that uses it fails at once with that cause instead of on its own timeout (#3381).
/// </summary>
public static class EmulatorThrottlingHook {
  /// <summary>Fails the test when it uses the emulator and the emulator has stopped working.</summary>
  [BeforeEvery(Test)]
  public static Task FailWhenTheEmulatorIsStuckAsync(TestContext context, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(context);
    return context.Metadata.TestDetails.TestClassArguments.OfType<ServiceBusEmulatorFixtureSource>().Any()
      ? ServiceBusEmulatorFixtureSource.Fixture.EnsureUsableAsync(cancellationToken)
      : Task.CompletedTask;
  }
}
