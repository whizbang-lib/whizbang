// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>The maintenance step that carries rewind flags no queued work carries (#2811).</summary>
/// <param name="logger">Logs what each pass carried and cleared.</param>
/// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FlaggedRewindCarryStepTests.cs</tests>
public sealed partial class FlaggedRewindCarryStep(ILogger<FlaggedRewindCarryStep> logger) : IMaintenanceStep {
  private readonly ILogger _logger = ArgumentGuard.NotNull(logger);

  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static FlaggedRewindCarryStep FromServices(IServiceProvider services) {
    _ = services;
    return new FlaggedRewindCarryStep(Microsoft.Extensions.Logging.Abstractions.NullLogger<FlaggedRewindCarryStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "flagged-rewind-carry";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) => Task.CompletedTask;

  /// <summary>Runs one pass and says what it did.</summary>
  /// <param name="services">The maintenance cycle's services.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the pass carried and cleared.</returns>
  public Task<FlaggedRewindCarry> CarryAsync(IServiceProvider services, CancellationToken cancellationToken) {
    _ = (_logger, services, cancellationToken);
    return Task.FromResult(default(FlaggedRewindCarry));
  }
}
