// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Configuration;
using Whizbang.Core.Diagnostics;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Observability;

/// <summary>
/// Hosted service that prints the Whizbang banner and logs the version on startup.
/// Banner can be suppressed via <see cref="WhizbangCoreOptions.ShowBanner"/> in code or
/// <c>Whizbang:ShowBanner = false</c> in configuration, which binds over it (#1014).
/// The version log line always fires regardless of banner setting.
/// Warns once when the process runs on a .NET runtime whose JIT can lose a local across an await (#3391).
/// Logger category: Whizbang.Startup
/// </summary>
/// <docs>operations/observability/logging-categories#startup</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Observability/WhizbangStartupLoggerTests.cs</tests>
public sealed partial class WhizbangStartupLogger(
  ILoggerFactory loggerFactory,
  IServiceInstanceProvider instanceProvider,
  WhizbangCoreOptions coreOptions) : IHostedService {

  private readonly ILogger _logger = loggerFactory.CreateLogger("Whizbang.Startup");

  // upstream-workaround: dotnet/runtime#137356 (the startup warning)
  /// <summary>The runtime the process runs on, unless the registration gives another.</summary>
  internal JitRuntime Runtime { get; init; } = JitRuntime.Current;

  /// <inheritdoc/>
  public Task StartAsync(CancellationToken cancellationToken) {
    var serviceName = instanceProvider.ServiceName;
    const string whizbangVersion = WhizbangVersionInfo.Version;

    // One banner switch: Whizbang:ShowBanner is applied to WhizbangCoreOptions.ShowBanner when the
    // options resolve, so configuration still overrides code without a second read here.
    var showBanner = coreOptions.ShowBanner;

    // Print ASCII art banner (suppressed by ShowBanner = false)
    WhizbangBanner.PrintHeader(serviceName, whizbangVersion: whizbangVersion, enabled: showBanner);

    // Always log version via ILogger (respects log level config)
    LogWhizbangVersion(_logger, whizbangVersion, serviceName);

    if (RuntimeAsyncJitFault.IsExposed(Runtime)) {
      LogLocalLostAcrossAwait(_logger, RuntimeAsyncJitFault.LocalLostAcrossAwait, Runtime.Version,
        WhizbangVersionInfo.QuickJitFixedRuntimeVersion);
    }

    return Task.CompletedTask;
  }

  /// <inheritdoc/>
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  [LoggerMessage(
    EventId = 1,
    Level = LogLevel.Information,
    Message = "Whizbang v{Version} initialized ({ServiceName})")]
  static partial void LogWhizbangVersion(ILogger logger, string version, string serviceName);

  [LoggerMessage(
    EventId = 2,
    Level = LogLevel.Warning,
    Message = "{Diagnostic}. The process runs on .NET {RuntimeVersion} with the JIT's quick first compile on, which can "
            + "leave a local null or zero after an await in a runtime-async method, with no exception "
            + "(dotnet/runtime#137356). Run on .NET {FixedVersion} or later. Until then set "
            + "<TieredCompilationQuickJit>false</TieredCompilationQuickJit> in the application's project file, or "
            + "DOTNET_TC_QuickJit=0 in the environment of the process, which wins over the project. "
            + "See https://whizbang-lib.github.io/docs/v1.0.0/operations/deployment/dotnet-11-quick-jit")]
  static partial void LogLocalLostAcrossAwait(ILogger logger, WhizbangRuntimeDiagnostic diagnostic, Version runtimeVersion, string fixedVersion);
}
