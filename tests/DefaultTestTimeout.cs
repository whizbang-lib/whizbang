// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using TUnit.Core;

namespace Whizbang.Tests.Shared;

/// <summary>
/// Runs every test that sets no <c>[Timeout]</c> of its own under a default timeout. Compiled into every test project
/// (Directory.Build.props).
/// </summary>
internal static class DefaultTestTimeout {
  /// <summary>The variable that overrides the default for a run: 45s, 10m or 1h, or <c>off</c> for none.</summary>
  internal const string VARIABLE = "WHIZBANG_DEFAULT_TEST_TIMEOUT";

  /// <summary>The default, in minutes.</summary>
  internal const int DEFAULT_MINUTES = 5;

  /// <summary>The default timeout.</summary>
  internal static TimeSpan Default => TimeSpan.FromMinutes(DEFAULT_MINUTES);

  /// <summary>Sets the run's default test timeout before any test is discovered.</summary>
  [Before(HookType.TestDiscovery)]
  public static void ApplyToTheRun(BeforeTestDiscoveryContext context) {
    // Not yet: the tests that ask for it come first.
  }

  /// <summary>Hands <paramref name="setDefault"/> the timeout <paramref name="setting"/> asks for, if any.</summary>
  internal static void Apply(string? setting, Action<TimeSpan> setDefault) {
    // Not yet: the tests that ask for it come first.
  }

  /// <summary>The timeout <paramref name="setting"/> asks for; null for none.</summary>
  internal static TimeSpan? Resolve(string? setting) => Default;
}
