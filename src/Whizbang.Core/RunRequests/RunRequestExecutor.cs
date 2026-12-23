// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// RED stub (#3290): the behavior lands in the GREEN commit.
#pragma warning disable CA1822, S2325, RCS1163, RCS1213, S1144, IDE0060, S1172, CA1823, IDE0052, S4136, CS0067, RCS1175, IDE0051, S3241, CA1801, CS1591, S1186

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Workers;

namespace Whizbang.Core.RunRequests;

/// <summary>Runs recorded run requests on the duty holder (#3290). Not yet implemented.</summary>
internal sealed class RunRequestExecutor(IOptions<RunRequestOptions> options, ILogger<RunRequestExecutor>? logger = null) {
  private readonly RunRequestOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
  private readonly ILogger? _logger = logger;

  public Task<int> RunPendingAsync(IServiceProvider services, CancellationToken ct) => Task.FromResult(0);

  public Task<bool> AnyWaitingForIdleGateAsync(IServiceProvider services, CancellationToken ct) => Task.FromResult(false);

  public Task<IReadOnlyList<RunRequest>> ClaimWaitingForIdleGateAsync(IServiceProvider services, CancellationToken ct) =>
    Task.FromResult<IReadOnlyList<RunRequest>>([]);

  public Task CompleteMaintenanceAsync(
      IServiceProvider services, IReadOnlyList<RunRequest> claimed, IReadOnlyList<RunTaskResult> passResults, CancellationToken ct) =>
    Task.CompletedTask;

  internal static IReadOnlyList<RunTaskResult> ResultsFor(RunRequest request, IReadOnlyList<RunTaskResult> passResults) => [];

  internal static RunRequestStatus StatusOf(IReadOnlyList<RunTaskResult> results) => RunRequestStatus.Pending;

  internal static Task ReportAsync(IServiceProvider services, RunRequest request, ILogger logger) => Task.CompletedTask;
}

/// <summary>The tick step that runs recorded run requests on the duty holder (#3290).</summary>
internal sealed class RunRequestTickStep(RunRequestExecutor executor) : IMaintenanceTickStep {
  public const string NAME = "run-requests";

  public string Name => NAME;

  public Task RunTickAsync(MaintenanceTickContext context) => executor.RunPendingAsync(context.Services, context.CancellationToken);
}
