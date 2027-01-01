// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Exceptions;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// What a test that needs a shared container does where Docker is absent: it skips on a developer machine and fails on CI,
/// where a skipped suite would report success having proved nothing (#3458).
/// </summary>
public class SharedContainerRequirementTests {
  [Test]
  public async Task DockerIsAbsent_OffCi_IsASkipThatNamesTheServiceAsync() {
    var thrown = SharedContainerRequirement.DockerIsAbsent("RabbitMQ", isCi: false);

    await Assert.That(thrown).IsTypeOf<SkipTestException>();
    await Assert.That(thrown.Message).Contains("RabbitMQ");
  }

  [Test]
  public async Task DockerIsAbsent_OnCi_IsAFailureThatNamesTheServiceAsync() {
    var thrown = SharedContainerRequirement.DockerIsAbsent("PostgreSQL", isCi: true);

    await Assert.That(thrown).IsTypeOf<InvalidOperationException>();
    await Assert.That(thrown.Message).Contains("PostgreSQL");
  }

  [Test]
  [Arguments("true", true)]
  [Arguments("1", true)]
  [Arguments("True", true)]
  [Arguments("false", false)]
  [Arguments("False", false)]
  [Arguments("0", false)]
  [Arguments("", false)]
  [Arguments(null, false)]
  public async Task IsCiValue_ReadsTheVariableAsCiSystemsSetItAsync(string? value, bool expected) {
    await Assert.That(SharedContainerRequirement.IsCiValue(value)).IsEqualTo(expected);
  }

  [Test]
  public async Task IsCi_ReadsTheCiVariableAsync() {
    await Assert.That(SharedContainerRequirement.IsCi).IsEqualTo(SharedContainerRequirement.IsCiValue(Environment.GetEnvironmentVariable("CI")));
  }
}
