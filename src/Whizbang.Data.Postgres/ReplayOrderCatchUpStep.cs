// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

// Transitional (#2810): remove before 1.0, with ReplayOrderCatchUpOptions, ReplayOrderCatchUp and migration 917's objects.

/// <summary>What one replay-order catch-up pass did (#2810, transitional).</summary>
/// <param name="Batches">The batches it walked.</param>
/// <param name="Walked">Cursors it walked.</param>
/// <param name="OutOfOrder">Cursors out of replay order.</param>
/// <param name="Declared">Rewinds it declared.</param>
/// <param name="Remaining">Cursors left.</param>
/// <param name="Status">The pass's status.</param>
public readonly record struct ReplayOrderCatchUpResult(int Batches, int Walked, int OutOfOrder, int Declared, long Remaining, string Status);

/// <summary>#2810, TRANSITIONAL: the one-time replay-order catch-up pass.</summary>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
public sealed class ReplayOrderCatchUpStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">The logger.</param>
  public ReplayOrderCatchUpStep(ILogger logger) => _logger = logger;

  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static ReplayOrderCatchUpStep FromServices(IServiceProvider services) {
    _ = services;
    return new ReplayOrderCatchUpStep(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
  }

  /// <inheritdoc />
  public string Name => "replay-order-catch-up";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) => Task.CompletedTask;

  /// <summary>Runs one pass.</summary>
  /// <param name="services">The services.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the pass did.</returns>
  public Task<ReplayOrderCatchUpResult> CatchUpAsync(IServiceProvider services, CancellationToken cancellationToken) {
    _ = (_logger, services, cancellationToken);
    return Task.FromResult(default(ReplayOrderCatchUpResult));
  }
}
