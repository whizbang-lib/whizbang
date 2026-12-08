// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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
/// A call count against the real health source with a counting reader, never a timing. The source runs on a fake clock
/// (#2935): three probes arrive inside one observe interval, the last one tick before it ends. Passes only when they cause
/// at most one read, and each still reports the roles.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Health/RoleAssignmentHealthSource.cs</code-under-test>
[Category("Core")]
[Category("Health")]
public class RoleAssignmentHealthProbeReadsTests {
  [Test]
  public async Task ThreeProbesInsideOneObserveInterval_ReadTheRoleStatusAtMostOnceAsync() {
    var reader = new CountingReader(new RoleAssignmentSnapshot(StartupDuties.MAINTAINER, RoleAssignmentState.Held,
      Guid.CreateVersion7(), 4, null, null, TimeSpan.FromSeconds(9), 4, null, null, null, null, 0));
    var time = new FakeTimeProvider();
    var interval = new InstanceAssignmentOptions().ObserveInterval;
    var source = new RoleAssignmentHealthSource(reader, Options.Create(new RoleAssignmentOptions()), null, time, interval);

    var reports = new List<ComponentHealth>();
    foreach (var advance in new[] { TimeSpan.Zero, interval / 2, (interval / 2) - TimeSpan.FromTicks(1) }) {
      time.Advance(advance);
      reports.Add(await source.ReportAsync(CancellationToken.None));
    }

    await Assert.That(reports.All(r => r.State == ComponentState.Operational)).IsTrue()
      .Because("every probe still reports the roles from a read");
    await Assert.That(reader.Reads).IsLessThanOrEqualTo(1)
      .Because("probes arrive every few seconds; the role status is read at most once per observe interval "
        + $"({new InstanceAssignmentOptions().ObserveInterval}), not once per probe ({reader.Reads} reads for 3 probes)");
  }

  /// <summary>
  /// The kept read ages on the source's clock: once a whole observe interval has passed, the next probe reads again and
  /// reports what the new read says (here, the role lapsed in between).
  /// </summary>
  [Test]
  public async Task AProbeAfterTheObserveInterval_ReadsAgain_AndReportsTheNewReadAsync() {
    var reader = new CountingReader(_held) { Next = _lapsed };
    var time = new FakeTimeProvider();
    var interval = TimeSpan.FromSeconds(10);
    var source = new RoleAssignmentHealthSource(reader, Options.Create(new RoleAssignmentOptions()), null, time, interval);

    var first = await source.ReportAsync(CancellationToken.None);
    time.Advance(interval);
    var second = await source.ReportAsync(CancellationToken.None);

    await Assert.That(reader.Reads).IsEqualTo(2).Because("a read is kept for one observe interval, not longer");
    await Assert.That(first.State).IsEqualTo(ComponentState.Operational);
    await Assert.That(second.State).IsEqualTo(ComponentState.Degraded)
      .Because("the second probe reports the second read, in which the role lapsed");
  }

  /// <summary>A failed read is not kept: the next probe reads again rather than repeating the failure for an interval.</summary>
  [Test]
  public async Task AFailedRead_IsNotKept_TheNextProbeReadsAgainAsync() {
    var reader = new CountingReader(_held) { FailFirst = true };
    var source = new RoleAssignmentHealthSource(reader, Options.Create(new RoleAssignmentOptions()), null,
      new FakeTimeProvider(), TimeSpan.FromSeconds(30));

    var failed = await source.ReportAsync(CancellationToken.None);
    var next = await source.ReportAsync(CancellationToken.None);

    await Assert.That(failed.State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(next.State).IsEqualTo(ComponentState.Operational).Because("the failure was not kept");
    await Assert.That(reader.Reads).IsEqualTo(2);
  }

  [Test]
  public async Task TheConstructor_RefusesANullClock_AndAnIntervalThatIsNotPositiveAsync() {
    var reader = new CountingReader(_held);
    var options = Options.Create(new RoleAssignmentOptions());
    await Assert.That(() => new RoleAssignmentHealthSource(reader, options, null, null!, TimeSpan.FromSeconds(1)))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new RoleAssignmentHealthSource(reader, options, null, new FakeTimeProvider(), TimeSpan.Zero))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task TheDefaultInterval_IsTheAssignmentMonitorsObserveIntervalAsync() {
    await Assert.That(RoleAssignmentHealthSource.DefaultObserveInterval).IsEqualTo(new InstanceAssignmentOptions().ObserveInterval);
  }

  private static readonly RoleAssignmentSnapshot _held = new(StartupDuties.MAINTAINER, RoleAssignmentState.Held,
    Guid.CreateVersion7(), 4, null, null, TimeSpan.FromSeconds(9), 4, null, null, null, null, 0);

  private static readonly RoleAssignmentSnapshot _lapsed = new(StartupDuties.MAINTAINER, RoleAssignmentState.Lapsed,
    Guid.CreateVersion7(), 4, null, null, null, 4, "lease expired", null, null, null, 0);

  private sealed class CountingReader(params RoleAssignmentSnapshot[] snapshots) : IRoleAssignmentReader {
    private int _reads;

    public int Reads => Volatile.Read(ref _reads);

    /// <summary>What every read after the first returns, when set.</summary>
    public RoleAssignmentSnapshot? Next { get; init; }

    /// <summary>Whether the first read throws.</summary>
    public bool FailFirst { get; init; }

    public Task<IReadOnlyList<RoleAssignmentSnapshot>> ReadAssignmentsAsync(CancellationToken cancellationToken) {
      var read = Interlocked.Increment(ref _reads);
      if (FailFirst && read == 1) {
        throw new InvalidOperationException("the role tables could not be read");
      }
      return Task.FromResult<IReadOnlyList<RoleAssignmentSnapshot>>(read > 1 && Next is { } next ? [next] : snapshots);
    }
  }
}
