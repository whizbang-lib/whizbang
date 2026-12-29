// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;

namespace Whizbang.Core.Diagnostics;

/// <summary>
/// What the .NET runtime decided its JIT settings from: its version, whether it compiles at run time, and the two places
/// it reads a setting from. A value of its own so <see cref="RuntimeAsyncJitFault"/> decides from its inputs alone.
/// </summary>
/// <param name="Version">The runtime's version, <see cref="Environment.Version"/>: a prerelease label is not in it.</param>
/// <param name="CompilesAtRunTime">False for a native AOT binary, which has no JIT.</param>
/// <param name="Configuration">Reads a <c>runtimeconfig.json</c> property by name; null when it is not set.</param>
/// <param name="EnvironmentVariable">Reads an environment variable by name; null or empty when it is not set.</param>
/// <docs>operations/deployment/dotnet-11-quick-jit#startup-warning</docs>
/// <tests>tests/Whizbang.Core.Tests/Diagnostics/RuntimeAsyncJitFaultTests.cs</tests>
internal sealed record JitRuntime(
    Version Version,
    bool CompilesAtRunTime,
    Func<string, object?> Configuration,
    Func<string, string?> EnvironmentVariable) {
  /// <summary>The runtime this process runs on.</summary>
  /// <docs>operations/deployment/dotnet-11-quick-jit#startup-warning</docs>
  /// <tests>tests/Whizbang.Core.Tests/Diagnostics/RuntimeAsyncJitFaultTests.cs:Current_ReadsThisProcessAsync</tests>
  public static JitRuntime Current { get; } = new(
    Environment.Version, RuntimeFeature.IsDynamicCodeCompiled, AppContext.GetData, Environment.GetEnvironmentVariable);
}
