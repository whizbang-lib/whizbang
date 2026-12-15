// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>RED stub (#3028): the collective models registration at host start.</summary>
public sealed class CollectiveModelRegistrationStartupStep : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "CollectiveModels";

  /// <summary>Creates the step.</summary>
  /// <param name="services">The host's services.</param>
  public CollectiveModelRegistrationStartupStep(IServiceProvider services) => ArgumentNullException.ThrowIfNull(services);

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, DependsOn = [FrameworkStartupSteps.MIGRATE], Blocking = true };

  /// <inheritdoc />
  public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
}
