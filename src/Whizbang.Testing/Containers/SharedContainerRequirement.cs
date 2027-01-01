// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>What a test that needs a shared container does when it cannot have one (#3458).</summary>
/// <tests>tests/Whizbang.Testing.Tests/Containers/SharedContainerRequirementTests.cs</tests>
internal static class SharedContainerRequirement {
  /// <summary>Whether this process runs on CI, which sets <c>CI</c>.</summary>
  internal static bool IsCi => IsCiValue(Environment.GetEnvironmentVariable("CI"));

  /// <summary>Whether a value of the <c>CI</c> variable says the run is on CI: anything but empty, <c>false</c> or <c>0</c>.</summary>
  /// <param name="value">The variable's value; null when it is not set.</param>
  internal static bool IsCiValue(string? value) =>
    !string.IsNullOrWhiteSpace(value) && !value.Equals("false", StringComparison.OrdinalIgnoreCase) && value != "0";
}
