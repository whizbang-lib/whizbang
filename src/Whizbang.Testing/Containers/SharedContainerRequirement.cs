// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Exceptions;

namespace Whizbang.Testing.Containers;

/// <summary>What a test that needs a shared container does when it cannot have one (#3458).</summary>
/// <tests>tests/Whizbang.Testing.Tests/Containers/SharedContainerRequirementTests.cs</tests>
/// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/SharedContainerReadinessTests.cs</tests>
internal static class SharedContainerRequirement {
  /// <summary>Whether this process runs on CI, which sets <c>CI</c>.</summary>
  internal static bool IsCi => IsCiValue(Environment.GetEnvironmentVariable("CI"));

  /// <summary>Whether a value of the <c>CI</c> variable says the run is on CI: anything but empty, <c>false</c> or <c>0</c>.</summary>
  /// <param name="value">The variable's value; null when it is not set.</param>
  internal static bool IsCiValue(string? value) =>
    !string.IsNullOrWhiteSpace(value) && !value.Equals("false", StringComparison.OrdinalIgnoreCase) && value != "0";

  /// <summary>
  /// What a test throws when it needs a shared container and Docker is not there: a skip on a developer machine, a failure on
  /// CI, where a suite that skipped itself would report success having proved nothing.
  /// </summary>
  /// <param name="service">What the container runs, as the message names it.</param>
  /// <param name="isCi">Whether this is a CI run (<see cref="IsCi"/>).</param>
  internal static Exception DockerIsAbsent(string service, bool isCi) => isCi
    ? new InvalidOperationException($"Docker is not available, so the shared {service} container cannot start. On CI that is a failure, not a skip.")
    : new SkipTestException($"The shared {service} container needs Docker, which is not available (it may not be running).");
}
