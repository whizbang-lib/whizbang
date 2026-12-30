// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3410: the EF Core coordinator's take-up of a schedule occurrence, which the outbox drain calls before it first
/// delivers an occurrence its instance was leased at the fire. Taken up, the occurrence is in flight and a cancel of its
/// schedule leaves it to finish; canceled first, the take-up is refused and the drain delivers nothing.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1850_AFiredOccurrenceNoDrainHasTakenUpIsCanceledWithItsSchedule.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class OccurrenceTakeUpCoordinatorTests : TemporalEngineTestBase {
  private static string _text(ScheduleRunStatus status) => ((short)status).ToString(System.Globalization.CultureInfo.InvariantCulture);

  [Test]
  public async Task TakeUp_OfAJustFiredOccurrence_MarksIt_AndACancelThenLeavesItToFinishAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await using var dbContext = CreateDbContext();
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions());

    var taken = await coordinator.TakeUpOccurrenceAsync(occurrence, instance);
    var canceled = await ManagerOf(instance).CancelAsync(schedule);

    await Assert.That(taken).IsTrue();
    await Assert.That(canceled).IsTrue();
    await Assert.That(await ScalarAsync<int>("SELECT status & 8 FROM wh_outbox WHERE message_id = @id", ("id", occurrence)))
      .IsEqualTo((int)MessageProcessingStatus.DeliveryStarted);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(1L).Because("the drain took it up: it is in flight and finishes");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));
  }

  [Test]
  public async Task TakeUp_OfAnOccurrenceItsScheduleCanceled_AnswersFalseAsync() {
    var instance = await RegisterInstanceAsync();
    var another = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    var (_, others) = await FireOneAsync(instance);
    await using var dbContext = CreateDbContext();
    // Through the coordinator's gate, as a host that bounds its database calls runs it.
    using var gate = new WorkCoordinatorGate(maxConcurrent: 1,
      logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkCoordinatorGate>.Instance);
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      dbContext, JsonContextRegistry.CreateCombinedOptions(), gate: gate);

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await coordinator.TakeUpOccurrenceAsync(occurrence, instance)).IsFalse()
      .Because("the cancel removed the just-fired occurrence: the drain that fetched it is told not to deliver it");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
    await Assert.That(await coordinator.TakeUpOccurrenceAsync(others, another)).IsFalse().Because("another instance holds that one");
    await Assert.That(await ScalarAsync<int>("SELECT status & 8 FROM wh_outbox WHERE message_id = @id", ("id", others))).IsEqualTo(0);
  }
}
