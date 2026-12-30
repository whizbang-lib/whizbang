// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3282: the partition a schedule is stored under, whose owner fires it. It is the partition of the schedule's stream
/// unless the definition names one, so schedules spread over the instances; before, every schedule that named none was
/// stored under partition 0 and one instance fired them all.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#a-schedules-partition</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1610_ARegisteredScheduleIsLeftAloneWhenItsDefinitionIsUnchanged.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleDefinition.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SchedulePartitionTests : ScheduleEngineTestBase {
  private readonly string _key = "partition-" + NewId().ToString("N");

  [Test]
  [Arguments(10_000)]
  [Arguments(16)]
  public async Task WithNoneNamed_ItIsTheStreamsPartition_UnderTheConfiguredCountAsync(int partitionCount) {
    var stream = await _streamOffPartitionZeroAsync(partitionCount);

    await ManagerOf(NewId(), partitionCount).CreateAsync(Hourly(_key, stream));

    await Assert.That((await ReadAsync(_key)).Partition).IsEqualTo(await _partitionOfAsync(stream, partitionCount))
      .Because("it is the number compute_partition gives the stream's own work, so one instance owns both");
  }

  [Test]
  [Arguments(0)]
  [Arguments(7)]
  public async Task APartitionTheDefinitionNames_IsUsedAsItIs_ZeroIncludedAsync(int named) {
    var stream = await _streamOffPartitionZeroAsync(10_000);

    await ManagerOf(NewId()).CreateAsync(Hourly(_key, stream) with { PartitionNumber = named });
    await Assert.That((await ReadAsync(_key)).Partition).IsEqualTo(named);

    await ManagerOf(NewId()).CreateAsync(Hourly(_key, stream) with { PartitionNumber = named });
    await Assert.That((await ReadAsync(_key)).Partition).IsEqualTo(named).Because("a later start names it again");
  }

  [Test]
  public async Task AScheduleStoredByTheEarlierRelease_StillFires_AndMovesWhenItIsNextRegistered_WithoutMovingItsFireAsync() {
    var instance = NewId();
    var stream = await _streamOffPartitionZeroAsync(10_000);
    await RegisterAsTheEarlierReleaseAsync(Hourly(_key, stream));
    await Assert.That((await ReadAsync(_key)).Partition).IsEqualTo(0).Because("that release names 0 for a partition nobody set");
    await MakeDueAsync(_key);
    await Assert.That(await ClaimAsync(instance)).IsEqualTo(1L).Because("a stored number always has an owner, so nothing stops firing");
    var fired = await ReadAsync(_key);

    await ManagerOf(instance).CreateAsync(Hourly(_key, stream));

    var after = await ReadAsync(_key);
    await Assert.That(after.Partition).IsEqualTo(await _partitionOfAsync(stream, 10_000));
    await Assert.That(after.NextFireAt).IsEqualTo(fired.NextFireAt);
  }

  [Test]
  public async Task DuringARollingDeploy_TheEarlierReleasesRegistration_DoesNotMoveItBack_ButOneItNamesIsTakenAsync() {
    var stream = await _streamOffPartitionZeroAsync(10_000);
    await ManagerOf(NewId()).CreateAsync(Hourly(_key, stream));

    await RegisterAsTheEarlierReleaseAsync(Hourly(_key, stream));
    await Assert.That((await ReadAsync(_key)).Partition).IsEqualTo(await _partitionOfAsync(stream, 10_000))
      .Because("0 from that release means nobody named one");

    await RegisterAsTheEarlierReleaseAsync(Hourly(_key, stream), partitionNumber: 7);
    await Assert.That((await ReadAsync(_key)).Partition).IsEqualTo(7);
  }

  private Task<int> _partitionOfAsync(Guid stream, int partitionCount) =>
    ScalarAsync<int>("SELECT compute_partition(@stream, @partitionCount)", (nameof(stream), stream), (nameof(partitionCount), partitionCount));

  /// <summary>A stream whose partition is not 0, the number stored before, so the two cannot be confused.</summary>
  private async Task<Guid> _streamOffPartitionZeroAsync(int partitionCount) {
    while (true) {
      var stream = NewId();
      if (await _partitionOfAsync(stream, partitionCount) != 0) {
        return stream;
      }
    }
  }
}
