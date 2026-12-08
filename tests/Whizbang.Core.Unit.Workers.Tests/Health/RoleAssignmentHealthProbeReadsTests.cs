// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Health;

/// <summary>
/// Census CPU finding (role status per probe): the <c>roles</c> health component reads every role's assignment on every
/// probe, uncached (<see cref="RoleAssignmentHealthSource.ReportAsync"/>), and each read is the role status query. With
/// two kubelet probes every 10 seconds per instance, an idle fleet read it 471 times a minute on the census (14.6% of all
/// database time, and its nested eviction check another 14.4%), against the 2 a minute per instance the assignment
/// monitor's own cadence needs (<see cref="InstanceAssignmentOptions.ObserveInterval"/>, 30 seconds).
/// </summary>
/// <remarks>
/// A call count against the real health source with a counting reader, never a timing. Three probes arrive inside one
/// observe interval (no time passes between them, so no clock is read by the test). Passes only when they cause at most
/// one read, and each still reports the roles. A fix is expected to take a <see cref="TimeProvider"/> (or report from the
/// assignment monitor's latest read), at which point this test pins it to a fake clock.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Health/RoleAssignmentHealthSource.cs</code-under-test>
[Category("Core")]
[Category("Health")]
public class RoleAssignmentHealthProbeReadsTests {
  [Test]
  public async Task ThreeProbesInsideOneObserveInterval_ReadTheRoleStatusAtMostOnceAsync() {
    var reader = new CountingReader(new RoleAssignmentSnapshot(StartupDuties.MAINTAINER, RoleAssignmentState.Held,
      Guid.CreateVersion7(), 4, null, null, TimeSpan.FromSeconds(9), 4, null, null, null, null, 0));
    var source = new RoleAssignmentHealthSource(reader, Options.Create(new RoleAssignmentOptions()));

    var reports = new List<ComponentHealth>();
    for (var probe = 0; probe < 3; probe++) {
      reports.Add(await source.ReportAsync(CancellationToken.None));
    }

    await Assert.That(reports.All(r => r.State == ComponentState.Operational)).IsTrue()
      .Because("every probe still reports the roles from a read");
    await Assert.That(reader.Reads).IsLessThanOrEqualTo(1)
      .Because("probes arrive every few seconds; the role status is read at most once per observe interval "
        + $"({new InstanceAssignmentOptions().ObserveInterval}), not once per probe ({reader.Reads} reads for 3 probes)");
  }

  private sealed class CountingReader(params RoleAssignmentSnapshot[] snapshots) : IRoleAssignmentReader {
    private int _reads;

    public int Reads => Volatile.Read(ref _reads);

    public Task<IReadOnlyList<RoleAssignmentSnapshot>> ReadAssignmentsAsync(CancellationToken cancellationToken) {
      Interlocked.Increment(ref _reads);
      return Task.FromResult<IReadOnlyList<RoleAssignmentSnapshot>>(snapshots);
    }
  }
}
