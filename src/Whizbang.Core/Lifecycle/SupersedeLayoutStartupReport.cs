// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// Says at start which layout each superseding event type resolved to and why (#2435), and warns about a configuration
/// entry that names no superseding type of this service, since it does nothing here.
/// </summary>
/// <param name="services">The host's services.</param>
/// <docs>fundamentals/events/superseding-events#startup-report</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/SupersedeLayoutStartupReportTests.cs</tests>
internal sealed partial class SupersedeLayoutStartupReport(IServiceProvider services) : IHostedService {
  /// <inheritdoc />
  public Task StartAsync(CancellationToken cancellationToken) {
    var logger = (ILogger?)services.GetService<ILogger<SupersedeLayoutStartupReport>>() ?? NullLogger.Instance;
    var layouts = services.GetRequiredService<SupersedeLayouts>();
    // Named only when it is logged: reading a type's name has a cost.
    if (logger.IsEnabled(LogLevel.Information)) {
      foreach (var type in layouts.Types) {
        var eventType = TypeNameFormatter.DisplayName(type.EventType);
        LogLayout(logger, eventType, type.Layout, type.MarkerReplay, type.Reason);
      }
    }
    foreach (var key in layouts.UnmatchedKeys) {
      LogUnmatched(logger, Configuration.SupersedingLayoutOptions.SECTION, key);
    }
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Superseding layout of {EventType}: {Layout}, marker replay {MarkerReplay} ({Reason})")]
  static partial void LogLayout(ILogger logger, string eventType, SupersedeLayout layout, MarkerReplay markerReplay, string reason);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "{Section}:Types:{Key} names no superseding event type of this service, so the entry does nothing here. Name the type as its full name, with or without its assembly")]
  static partial void LogUnmatched(ILogger logger, string section, string key);
}
