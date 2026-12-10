// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Startup;

namespace Whizbang.Core.Tests.Health;

/// <summary>
/// #2960: the sources whose contract is "never Faulted" declare it, so the aggregator holds them to Degraded even when
/// their read does not answer in time (the aggregator side is in
/// <c>tests/Whizbang.Core.Component.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs</c>).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Health/IWhizbangHealthSource.cs</code-under-test>
[Category("Health")]
public class HealthSourceCeilingTests {
  [Test]
  public async Task TheRolesAndAssignmentSources_DeclareADegradedCeilingAsync() {
    IWhizbangHealthSource roles = new RoleAssignmentHealthSource(
      new NeverReader(), Options.Create(new RoleAssignmentOptions()));
    IWhizbangHealthSource assignment = new InstanceAssignmentHealthSource(
      InstanceAssignments.Monitor(null, new FixedInstance(), new FakeTimeProvider()));
    IWhizbangHealthSource unlimited = new UndeclaredSource();

    await Assert.That(roles.WorstState).IsEqualTo(ComponentState.Degraded)
      .Because("a role nobody holds, or a read that fails, is Degraded, never Faulted");
    await Assert.That(assignment.WorstState).IsEqualTo(ComponentState.Degraded);
    await Assert.That(unlimited.WorstState).IsEqualTo(ComponentState.Faulted)
      .Because("a source that declares nothing can report anything, as before");
  }

  /// <summary>A source that declares no ceiling of its own.</summary>
  private sealed class UndeclaredSource : IWhizbangHealthSource {
    public string Component => "event-store";
    public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken)
      => new(new ComponentHealth(ComponentState.Operational));
  }

  private sealed class NeverReader : IRoleAssignmentReader {
    public Task<IReadOnlyList<RoleAssignmentSnapshot>> ReadAssignmentsAsync(CancellationToken cancellationToken)
      => throw new NotSupportedException("never read");
  }
}
