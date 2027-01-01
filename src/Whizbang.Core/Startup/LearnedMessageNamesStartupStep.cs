// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Startup;

/// <summary>
/// Reads back the names other services gave messages of this one (#3375), on every instance, before it reads a message: an event
/// stored under such a name is of a type this service has, and nothing in the build says so. What the type has come to be
/// applied by since is registered for its names too.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Startup/LearnedMessageNamesStartupStepTests.cs:AStart_ReadsBackTheNamesThatWereKept_AsTheTypeTheyWereReadAsAsync</tests>
internal sealed class LearnedMessageNamesStartupStep(IServiceScopeFactory scopeFactory) : IStartupStep {
  private readonly IServiceScopeFactory _scopeFactory = scopeFactory;

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() {
    Name = FrameworkStartupSteps.LEARNED_NAMES,
    DependsOn = [FrameworkStartupSteps.MIGRATE],
  };

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    if (scope.ServiceProvider.GetService<IWorkCoordinator>() is not { } workCoordinator) {
      return new StartupStepReport(StartupStepOutcome.Skipped, "no work coordinator is registered");
    }
    var kept = await workCoordinator.GetLearnedMessageNamesAsync(cancellationToken).ConfigureAwait(false);
    foreach (var name in kept) {
      LearnedMessageNames.Registered.Learn(name);
    }
    // One this build has itself needs nothing more: its associations were registered with the rest.
    var learned = kept.Where(static name => LearnedMessageNames.Registered.Find(name.Name) is not null).ToList();
    if (learned.Count > 0) {
      await workCoordinator.KeepLearnedMessageNamesAsync(learned, cancellationToken).ConfigureAwait(false);
    }
    return new StartupStepReport(StartupStepOutcome.Completed);
  }
}
