// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// RED stub (#3290): the behavior lands in the GREEN commit.
#pragma warning disable CA1822, S2325, RCS1163, RCS1213, S1144, IDE0060, S1172, CA1823, IDE0052, S4136, CS0067, RCS1175, IDE0051, S3241, CA1801, CS1591, S1186

using Microsoft.Extensions.Logging;
using Whizbang.Core.Commands.System;

namespace Whizbang.Core.RunRequests;

/// <summary>Records a run request on the instance that receives its command (#3290). Not yet implemented.</summary>
internal sealed class RunRequestIntake(IServiceProvider services, ILogger<RunRequestIntake>? logger = null) {
  private readonly IServiceProvider _services = services;
  private readonly ILogger? _logger = logger;

  public Task<RunRequestSubmitted?> SubmitAsync(IRunNowCommand command, CancellationToken cancellationToken) =>
    Task.FromResult<RunRequestSubmitted?>(null);

  public Task<RunRequestSubmitted?> SubmitAsync(RunRequestSubmission submission, CancellationToken cancellationToken) =>
    Task.FromResult<RunRequestSubmitted?>(null);

  internal static IReadOnlyList<string>? KnownNames(IServiceProvider services, string kind) => null;
}
