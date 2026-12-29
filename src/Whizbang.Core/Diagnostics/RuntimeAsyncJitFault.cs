// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;

namespace Whizbang.Core.Diagnostics;

/// <summary>
/// Whether a process is exposed to the JIT fault of .NET 11.0.0 and 11.0.1 that loses a local variable across an await
/// (#3391): the quick first compile of a runtime-async method can leave a live local out of what it saves on suspension.
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/runtime#137356. The package's build targets turn the quick compile off for an application
/// built with an affected SDK; this finds the process they did not reach. The first fixed version is written once, in
/// <c>buildTransitive/SoftwareExtravaganza.Whizbang.Core.targets</c>, and stamped into the library at build.
/// </para>
/// <para>
/// The effective setting is worked out as the runtime does it (dotnet/runtime v11.0.0,
/// <c>Configuration::GetKnobBooleanValue</c> and <c>CLRConfig::GetConfigValue</c>): an environment variable wins over
/// <c>runtimeconfig.json</c>, <c>DOTNET_</c> over <c>COMPlus_</c>, and the default is on.
/// </para>
/// </remarks>
/// <docs>operations/deployment/dotnet-11-quick-jit</docs>
/// <tests>tests/Whizbang.Core.Tests/Diagnostics/RuntimeAsyncJitFaultTests.cs</tests>
internal static class RuntimeAsyncJitFault {
  private const int MAX_HEX_DIGITS = 8;
  private static readonly SearchValues<char> _hexDigits = SearchValues.Create("0123456789abcdefABCDEF");

  /// <summary>What the startup warning reports.</summary>
  /// <docs>operations/deployment/dotnet-11-quick-jit#startup-warning</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Observability/WhizbangStartupLoggerTests.cs:HostStart_OnAnAffectedRuntime_WarnsOnceNamingTheCauseAndTheFixAsync</tests>
  internal static readonly WhizbangRuntimeDiagnostic LocalLostAcrossAwait =
    new("WHIZ713", "This .NET runtime can lose a local variable across an await");

  private static readonly Version _firstFixed =
    Version.Parse(WhizbangVersionInfo.QuickJitFixedRuntimeVersion);

  /// <summary>Whether the runtime has the fault and the quick compile that triggers it is on.</summary>
  /// <param name="runtime">What the runtime decided its settings from.</param>
  /// <returns><see langword="true"/> when a local can be lost.</returns>
  /// <docs>operations/deployment/dotnet-11-quick-jit#precedence</docs>
  /// <tests>tests/Whizbang.Core.Tests/Diagnostics/RuntimeAsyncJitFaultTests.cs:EveryCombinationOfTheFourConditions_IsExposedOnlyWhenAllHoldAsync</tests>
  internal static bool IsExposed(JitRuntime runtime) =>
    runtime.Version.Major == _firstFixed.Major
    && runtime.Version < _firstFixed
    && runtime.CompilesAtRunTime
    && _isOn(runtime, "TieredCompilation", "System.Runtime.TieredCompilation")
    && _isOn(runtime, "TC_QuickJit", "System.Runtime.TieredCompilation.QuickJit");

  private static bool _isOn(JitRuntime runtime, string variable, string property) {
    var value = runtime.EnvironmentVariable("DOTNET_" + variable);
    if (string.IsNullOrEmpty(value)) {
      value = runtime.EnvironmentVariable("COMPlus_" + variable);
    }
    return _readVariable(value) ?? (runtime.Configuration(property) is not string configured || configured == "true");
  }

  /// <summary>
  /// An environment value as the runtime's <c>strtoul(value, 16)</c> reads it: whether it is other than zero, or null when
  /// it is not a 32-bit number, which the runtime treats as not set. "false" is the number 0xfa, so it is on.
  /// </summary>
  private static bool? _readVariable(string? value) {
    var digits = value.AsSpan().TrimStart(" \t\n\v\f\r");
    if (digits is ['+' or '-', ..]) {
      digits = digits[1..];
    }
    var prefixed = digits is ['0', 'x' or 'X', ..];
    if (prefixed) {
      digits = digits[2..];
    }
    var end = digits.IndexOfAnyExcept(_hexDigits);
    digits = end < 0 ? digits : digits[..end];
    if (digits.IsEmpty) {
      return prefixed ? false : null;
    }
    var significant = digits.TrimStart('0').Length;
    return significant > MAX_HEX_DIGITS ? null : significant > 0;
  }
}
