// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// Scheduled erasure on the temporal engine over PostgreSQL (#3009): a scheduled erasure survives a restart, fires once
/// at its time, and erases exactly as an erasure asked for directly does (the same feed entry, cascade and tombstone,
/// recorded as scheduled); a canceled one never fires; a rescheduled one fires only at its new time; and each level
/// erases only its slice. Time is the test's clock, handed to the engine's claim: nothing waits.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureScheduler.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/ScheduledSubjectErasureReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresPendingSubjectErasureCatalog.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
[Category("Integration")]
[Category("Postgres")]
public class ScheduledErasureTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
  private const string EMAIL = "scheduled@example.com";
  private const string INTERESTS = "kites-and-maps";
  private const string IBAN = "XX00SCHEDULED00000001";

  private static MemberRegistered _registration(Guid member) => new() {
    MemberId = member,
    Email = EMAIL,
    Interests = INTERESTS,
    Iban = IBAN,
    Phone = "+1-555-0100",
    Region = "EU",
  };

  [Test]
  [Timeout(300_000)]
  public async Task AScheduledErasure_SurvivesARestart_FiresOnceAtItsTime_AndErasesAsOneAskedForDirectlyDoesAsync(CancellationToken cancellationToken) {
    var clock = new ErasureClock(_start);
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var scheduledMember = (Guid)TrackedGuid.New();
    var directMember = (Guid)TrackedGuid.New();
    var authority = (Guid)TrackedGuid.New();
    var due = _start.AddDays(30);
    PendingSubjectErasure pending;
    await using (var first = await ErasureService.StartAsync(databases, cancellationToken, withWorkers: true, configure: s => clock.Register(s))) {
      await first.CommitAndDrainAsync(scheduledMember, _registration(scheduledMember), cancellationToken);
      await first.CommitAndDrainAsync(directMember, _registration(directMember), cancellationToken);
      await first.StopAsync();
      pending = await first.Services.GetRequiredService<ISubjectErasureScheduler>().ScheduleSubjectAsync(scheduledMember, due, authority, cancellationToken);
    }

    // A new instance of the service, after the one that scheduled it is gone.
    await using var service = await ErasureService.StartAsync(databases, cancellationToken, configure: s => clock.Register(s));
    var scheduler = service.Services.GetRequiredService<ISubjectErasureScheduler>();
    var listedAfterRestart = await scheduler.ListAsync(cancellationToken: cancellationToken);
    var firedEarly = await service.FireDueAsync(due.AddSeconds(-1), cancellationToken);
    var cardBefore = await service.TextOfAsync<ContactCardModel>(cancellationToken);
    clock.Advance(TimeSpan.FromDays(30));
    var fired = await service.FireDueAsync(clock.GetUtcNow(), cancellationToken);
    var firedAgain = await service.FireDueAsync(clock.GetUtcNow().AddDays(365), cancellationToken);
    await service.Eraser.EraseSubjectAsync(directMember, cancellationToken: cancellationToken);
    var progress = await service.Follower.PollAsync(cancellationToken);

    await Assert.That(pending.DueAt).IsEqualTo(due);
    await Assert.That(listedAfterRestart).IsEquivalentTo([pending]).Because("the schedule is in the database, not in the instance that made it");
    await Assert.That(firedEarly).IsEmpty().Because("a second before its time it has not fired");
    await Assert.That(cardBefore).Contains(scheduledMember.ToString());
    await Assert.That(fired).IsEquivalentTo([new ScheduledSubjectErasure(scheduledMember, null, null)]);
    await Assert.That(firedAgain).IsEmpty().Because("a one-shot fires once");
    await Assert.That(await scheduler.ListAsync(cancellationToken: cancellationToken)).IsEmpty();
    await Assert.That(progress.Cursor).IsEqualTo(2L);
    var feed = await service.Services.GetRequiredService<ISubjectKeyStore>().ReadErasuresAsync(0, 10, cancellationToken);
    await Assert.That(feed.Select(e => e.Selector.Origin)).IsEquivalentTo([SubjectErasureOrigin.Scheduled, SubjectErasureOrigin.OnDemand]);
    await Assert.That(feed[0].Selector.Subjects).IsEquivalentTo([scheduledMember]);
    await Assert.That(feed[0].Removed.Count).IsEqualTo(feed[1].Removed.Count);
    await Assert.That(feed[0].ErasedAt).IsEqualTo(due).Because("the erasure is dated when it fired, on the store's clock");
    var tombstones = (await service.TombstonesAsync(cancellationToken)).Split(" | ");
    await Assert.That(tombstones[0]).StartsWith("scheduled:");
    await Assert.That(tombstones[1]).StartsWith("on_demand:");
    await Assert.That(tombstones[0]["scheduled".Length..]).IsEqualTo(tombstones[1]["on_demand".Length..])
      .Because("one erase path: the scheduled erasure's cascade and tombstone are those of the direct one");
    await Assert.That(await service.TextOfAsync<ContactCardModel>(cancellationToken)).DoesNotContain(EMAIL).And.DoesNotContain(IBAN);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "subject"), ("origin", "scheduled"))).IsEqualTo(1);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "subject"), ("origin", "on_demand"))).IsEqualTo(1);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.KEYS_DESTROYED, ("origin", "scheduled"))).IsEqualTo(feed[0].Removed.Count);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.STREAMS_REBUILT)).IsEqualTo(2).Because("each member's contact card was rebuilt redacted");
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.HASHES_CLEARED)).IsEqualTo(2);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.SNAPSHOTS_REDACTED)).IsGreaterThanOrEqualTo(2);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.CASCADE_LAG)).IsEqualTo(0);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.CASCADE_STALLED)).IsEqualTo(0);
  }

  [Test]
  [Timeout(300_000)]
  public async Task ACanceledErasure_NeverFires_ARescheduledOneFiresOnlyAtItsNewTime_AndEachLevelErasesItsSliceAsync(CancellationToken cancellationToken) {
    var clock = new ErasureClock(_start);
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    await using var service = await ErasureService.StartAsync(databases, cancellationToken, configure: s => clock.Register(s));
    var store = service.Services.GetRequiredService<ISubjectKeyStore>();
    var scheduler = service.Services.GetRequiredService<ISubjectErasureScheduler>();
    var canceledMember = (Guid)TrackedGuid.New();
    var movedMember = (Guid)TrackedGuid.New();
    var authority = (Guid)TrackedGuid.New();
    SubjectKeyRef movedDefault = new(movedMember, DataClass.PersonalData);
    SubjectKeyRef movedMarketing = new(movedMember, DataClass.PersonalData, "Marketing");
    SubjectKeyRef movedFinancial = new(movedMember, DataClass.Financial);
    SubjectKeyRef canceledDefault = new(canceledMember, DataClass.PersonalData);
    await store.GetOrCreateManyAsync([movedDefault, movedMarketing, movedFinancial, canceledDefault], cancellationToken);
    var first = _start.AddDays(10);
    var second = _start.AddDays(20);

    var canceled = await scheduler.ScheduleSubjectAsync(canceledMember, first, authority, cancellationToken);
    var purpose = await scheduler.ScheduleSubjectPurposeAsync(movedMember, DataClass.PersonalData, "Marketing", first, authority, cancellationToken);
    var byClass = await scheduler.ScheduleSubjectClassAsync(movedMember, DataClass.Financial, first, authority, cancellationToken);
    var listedForMoved = await scheduler.ListAsync(movedMember, cancellationToken);
    var listedAll = await scheduler.ListAsync(cancellationToken: cancellationToken);
    var wasCanceled = await scheduler.CancelAsync(canceled.Id, cancellationToken);
    var canceledTwice = await scheduler.CancelAsync(canceled.Id, cancellationToken);
    var moved = await scheduler.RescheduleAsync(byClass.Id, second, cancellationToken);
    var movedACanceledOne = await scheduler.RescheduleAsync(canceled.Id, second, cancellationToken);
    var firedAtTheFirstTime = await service.FireDueAsync(first, cancellationToken);
    var heldAfterTheFirst = await store.DescribeAsync(new SubjectKeySelector { Subjects = [movedMember, canceledMember] }, cancellationToken);
    var movedAFiredOne = await scheduler.RescheduleAsync(purpose.Id, second, cancellationToken);
    var firedJustBeforeTheSecond = await service.FireDueAsync(second.AddSeconds(-1), cancellationToken);
    var firedAtTheSecond = await service.FireDueAsync(second, cancellationToken);
    var firedLongAfter = await service.FireDueAsync(second.AddDays(3650), cancellationToken);

    await Assert.That(listedForMoved.Select(p => p.Id)).IsEquivalentTo([purpose.Id, byClass.Id]);
    await Assert.That(listedAll.Count).IsEqualTo(3);
    await Assert.That(wasCanceled).IsTrue();
    await Assert.That(canceledTwice).IsFalse();
    await Assert.That(moved).IsEqualTo(byClass with { DueAt = second });
    await Assert.That(movedACanceledOne).IsNull();
    await Assert.That(firedAtTheFirstTime).IsEquivalentTo([new ScheduledSubjectErasure(movedMember, DataClass.PersonalData, "Marketing")])
      .Because("the canceled one never fires, and the moved one no longer fires at its first time");
    await Assert.That(heldAfterTheFirst).IsEquivalentTo([movedDefault, movedFinancial, canceledDefault])
      .Because("a purpose's erasure leaves the subject's other keys");
    await Assert.That(movedAFiredOne).IsNull().Because("an erasure that has fired is no longer pending");
    await Assert.That(firedJustBeforeTheSecond).IsEmpty();
    await Assert.That(firedAtTheSecond).IsEquivalentTo([new ScheduledSubjectErasure(movedMember, DataClass.Financial, null)]);
    await Assert.That(firedLongAfter).IsEmpty().Because("a canceled erasure never fires, however long after");
    await Assert.That(await store.DescribeAsync(new SubjectKeySelector { Subjects = [movedMember, canceledMember] }, cancellationToken))
      .IsEquivalentTo([movedDefault, canceledDefault]);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "purpose"), ("origin", "scheduled"))).IsEqualTo(1);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "class"), ("origin", "scheduled"))).IsEqualTo(1);
  }
}
