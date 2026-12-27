// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// One bound per start (#3306): a test that starts a container in its own body runs under the start's deadline plus its
/// own work. Pooler tests ran under five minutes while the pooler's start may take fifteen, so a slow start was reported
/// as "Test '...' timed out" instead of naming what it waited for.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/ContainerStartTimeoutAttribute.cs</code-under-test>
public class ContainerStartTimeoutAttributeTests {
  [Test]
  [ContainerStartTimeout(1_000)]
  public async Task ATestThatStartsAContainer_RunsUnderTheStartDeadline_PlusItsOwnWorkAsync(CancellationToken cancellationToken) =>
    await Assert.That(TestContext.Current!.Metadata.TestDetails.Timeout)
      .IsEqualTo(ReaperFreeContainers.DefaultStartDeadline + TimeSpan.FromSeconds(1));

  /// <summary>
  /// WHIZ616 (#3309) finds these two by name in the project it analyzes; renamed here alone, it would find nothing and
  /// report nothing.
  /// </summary>
  [Test]
  public async Task TheAttributes_HaveTheNamesTheBuildLooksForAsync() {
    await Assert.That(typeof(WaitsOnContainerStartAttribute).FullName).IsEqualTo("Whizbang.Testing.Containers.WaitsOnContainerStartAttribute");
    await Assert.That(typeof(ContainerStartTimeoutAttribute).FullName).IsEqualTo("Whizbang.Testing.Containers.ContainerStartTimeoutAttribute");
  }
}
