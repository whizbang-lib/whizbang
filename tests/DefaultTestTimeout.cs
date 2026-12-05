// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Text.RegularExpressions;
using TUnit.Core;

namespace Whizbang.Tests.Shared;

/// <summary>
/// Runs every test that sets no <c>[Timeout]</c> of its own under a default timeout. Compiled into every test project,
/// samples included (Directory.Build.props).
/// </summary>
/// <remarks>
/// <para>
/// A test that waits on something that never completes used to hold its module until the hang dump ended it (#2733):
/// the keyed <c>[NotInParallel]</c> tests queued behind it never started and the TRX named nothing. Under the default,
/// such a test fails by name ("Test '&lt;name&gt;' timed out after ...") and the module runs on.
/// </para>
/// <para>
/// The default is set through TUnit's own setting for it, before any test is discovered, so an explicit
/// <c>[Timeout]</c> on a test, its class or its assembly still wins. It covers the test body; TUnit bounds hooks by
/// its separate hook timeout. It is shorter than the shortest hang dump timeout any CI suite takes, so it fires first
/// (.github/scripts/tests/DefaultTestTimeout.Tests.ps1 checks both). <see cref="VARIABLE"/> overrides it for a run.
/// </para>
/// </remarks>
internal static partial class DefaultTestTimeout {
  /// <summary>The variable that overrides the default for a run: 45s, 10m or 1h, or <c>off</c> for none.</summary>
  internal const string VARIABLE = "WHIZBANG_DEFAULT_TEST_TIMEOUT";

  /// <summary>
  /// The default, in minutes: about six times the slowest test CI runs without a <c>[Timeout]</c> of its own, and half
  /// the shortest hang dump timeout (docs/TEST-PROJECTS.md, "Default test timeout").
  /// </summary>
  internal const int DEFAULT_MINUTES = 5;

  /// <summary>The default timeout.</summary>
  internal static TimeSpan Default => TimeSpan.FromMinutes(DEFAULT_MINUTES);

  /// <summary>Sets the run's default test timeout before any test is discovered.</summary>
  [Before(HookType.TestDiscovery)]
  public static void ApplyToTheRun(BeforeTestDiscoveryContext context) =>
    Apply(Environment.GetEnvironmentVariable(VARIABLE), timeout => context.Settings.Timeouts.DefaultTestTimeout = timeout);

  /// <summary>Hands <paramref name="setDefault"/> the timeout <paramref name="setting"/> asks for, if any.</summary>
  internal static void Apply(string? setting, Action<TimeSpan> setDefault) {
    if (Resolve(setting) is { } timeout) {
      setDefault(timeout);
    }
  }

  /// <summary>
  /// The timeout <paramref name="setting"/> asks for: the default when it is unset, none for <c>off</c>, else a whole
  /// number of seconds, minutes or hours (45s, 10m, 1h). Anything else is refused, so a misread setting never silently
  /// changes how long every test may run.
  /// </summary>
  internal static TimeSpan? Resolve(string? setting) {
    if (string.IsNullOrEmpty(setting)) {
      return Default;
    }
    if (string.Equals(setting, "off", StringComparison.OrdinalIgnoreCase)) {
      return null;
    }
    var match = _durationPattern().Match(setting);
    if (!match.Success) {
      throw new ArgumentException($"{VARIABLE} '{setting}' is not off or a whole number of seconds, minutes or hours, such as 10m.", nameof(setting));
    }
    var amount = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    return match.Groups[2].Value switch {
      "s" => TimeSpan.FromSeconds(amount),
      "m" => TimeSpan.FromMinutes(amount),
      _ => TimeSpan.FromHours(amount),
    };
  }

  [GeneratedRegex("^([1-9][0-9]*)([smh])$")]
  private static partial Regex _durationPattern();
}
