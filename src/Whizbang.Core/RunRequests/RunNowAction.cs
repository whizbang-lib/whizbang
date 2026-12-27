// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.RunRequests;

/// <summary>
/// One named thing an operator can run now (#3290): an integrity check or a pass of a timed worker. The kind and name
/// are what a request names; the set of registered actions is the set of names a request may name, so a worker
/// registered later is triggerable with no new command.
/// </summary>
/// <remarks>
/// Registered next to the worker it runs, with
/// <see cref="RunRequestServiceCollectionExtensions.AddRunNowAction(IServiceCollection, string, string, Func{RunNowActionContext, Task{RunNowActionResult}}, bool)"/>.
/// The maintenance cycle's tasks and steps are not actions: their names are read from the cycle itself.
/// </remarks>
/// <docs>operations/infrastructure/run-on-demand#kinds-and-names</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs</tests>
public interface IRunNowAction {
  /// <summary>The kind it belongs to (<see cref="RunRequestKinds.INTEGRITY"/> or <see cref="RunRequestKinds.WORKER"/>).</summary>
  string Kind { get; }

  /// <summary>The name a request names it by.</summary>
  string Name { get; }

  /// <summary>Whether it can be limited to one origin service (<see cref="RunRequest.OriginServiceId"/>).</summary>
  bool AcceptsOrigin { get; }

  /// <summary>Runs one pass now, on the duty holder.</summary>
  /// <param name="context">The request and a scope's services.</param>
  /// <returns>How the pass ended; a pass that throws is recorded as failed.</returns>
  Task<RunNowActionResult> RunAsync(RunNowActionContext context);
}

/// <summary>What an action is given (#3290).</summary>
/// <param name="Services">
/// A plain scope's services, on no maintenance lane slot (#3344). Work that belongs on the lane opens its own scope with
/// <see cref="Workers.MaintenanceLaneScope.CreateAsync(IServiceScopeFactory, Workers.MaintenanceLaneSlot, string?, System.Threading.CancellationToken)"/>.
/// </param>
/// <param name="Request">The request being run.</param>
/// <param name="Now">The tick's time.</param>
/// <param name="CancellationToken">Shutdown.</param>
/// <docs>operations/infrastructure/run-on-demand#kinds-and-names</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs</tests>
public sealed record RunNowActionContext(IServiceProvider Services, RunRequest Request, DateTimeOffset Now, CancellationToken CancellationToken);

/// <summary>How an action's pass ended (#3290).</summary>
/// <param name="Outcome">Ran, skipped or refused (a failure is a thrown exception).</param>
/// <param name="Detail">Why it was skipped or refused, or what it did; optional.</param>
/// <docs>operations/infrastructure/run-on-demand#reporting-back</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs</tests>
public readonly record struct RunNowActionResult(RunTaskOutcome Outcome, string? Detail = null) {
  /// <summary>The pass ran.</summary>
  /// <param name="detail">What it did, optionally.</param>
  /// <returns>The result.</returns>
  public static RunNowActionResult Ran(string? detail = null) => new(RunTaskOutcome.Ran, detail);

  /// <summary>The pass did not run, by a precondition of its own.</summary>
  /// <param name="reason">Why.</param>
  /// <returns>The result.</returns>
  public static RunNowActionResult Skipped(string reason) => new(RunTaskOutcome.Skipped, reason);

  /// <summary>The pass refused to run now.</summary>
  /// <param name="reason">Why.</param>
  /// <returns>The result.</returns>
  public static RunNowActionResult Refused(string reason) => new(RunTaskOutcome.Refused, reason);
}

/// <summary>An <see cref="IRunNowAction"/> over a delegate (#3290).</summary>
/// <docs>operations/infrastructure/run-on-demand#kinds-and-names</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs</tests>
public sealed class RunNowAction : IRunNowAction {
  private readonly Func<RunNowActionContext, Task<RunNowActionResult>> _run;

  /// <summary>Creates the action.</summary>
  /// <param name="kind">Its kind.</param>
  /// <param name="name">Its name.</param>
  /// <param name="run">The pass.</param>
  /// <param name="acceptsOrigin">Whether it can be limited to one origin service.</param>
  public RunNowAction(string kind, string name, Func<RunNowActionContext, Task<RunNowActionResult>> run, bool acceptsOrigin = false) {
    ArgumentException.ThrowIfNullOrWhiteSpace(kind);
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    ArgumentNullException.ThrowIfNull(run);
    Kind = kind;
    Name = name;
    AcceptsOrigin = acceptsOrigin;
    _run = run;
  }

  /// <inheritdoc />
  public string Kind { get; }

  /// <inheritdoc />
  public string Name { get; }

  /// <inheritdoc />
  public bool AcceptsOrigin { get; }

  /// <inheritdoc />
  public Task<RunNowActionResult> RunAsync(RunNowActionContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _run(context);
  }
}

/// <summary>
/// Decides whether a service runs a request (#3290). Every receiving service asks it before recording a request; a
/// rejection is recorded on the request's row as a refusal with its reason. Register the application's own with
/// <see cref="RunRequestServiceCollectionExtensions.AddRunRequestAuthorizer{TAuthorizer}(IServiceCollection)"/>; the
/// default (<see cref="DefaultRunRequestAuthorizer"/>) allows every request.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#authorization</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestIntakeTests.cs:AnAuthorizerThatRejects_RecordsTheRequestRefused_WithItsReasonAsync</tests>
public interface IRunRequestAuthorizer {
  /// <summary>Decides whether to run <paramref name="submission"/>.</summary>
  /// <param name="submission">The request.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Allow, or a rejection with its reason.</returns>
  ValueTask<RunRequestAuthorization> AuthorizeAsync(RunRequestSubmission submission, CancellationToken cancellationToken);
}

/// <summary>An authorizer's answer (#3290).</summary>
/// <param name="Allowed">Whether the request is recorded to run.</param>
/// <param name="Reason">Why it is rejected; null when allowed.</param>
/// <docs>operations/infrastructure/run-on-demand#authorization</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestIntakeTests.cs:AnAuthorizerThatRejects_RecordsTheRequestRefused_WithItsReasonAsync</tests>
public readonly record struct RunRequestAuthorization(bool Allowed, string? Reason) {
  /// <summary>Run it.</summary>
  /// <returns>The answer.</returns>
  public static RunRequestAuthorization Allow() => new(true, null);

  /// <summary>Refuse it.</summary>
  /// <param name="reason">Why; recorded on the request.</param>
  /// <returns>The answer.</returns>
  public static RunRequestAuthorization Reject(string reason) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    return new(false, reason);
  }
}

/// <summary>
/// The authorizer a service uses when the application registers none: every request is allowed. An on-demand run is
/// work the framework already does on a schedule, on the duty holder, behind the idle gate unless the request passes over
/// it, so running it sooner loosens nothing; the control-plane boundary is the trust boundary, as for every system command.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#authorization</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestIntakeTests.cs:TheDefaultAuthorizer_AllowsEveryRequestAsync</tests>
public sealed class DefaultRunRequestAuthorizer : IRunRequestAuthorizer {
  /// <inheritdoc />
  public ValueTask<RunRequestAuthorization> AuthorizeAsync(RunRequestSubmission submission, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(submission);
    return ValueTask.FromResult(RunRequestAuthorization.Allow());
  }
}
